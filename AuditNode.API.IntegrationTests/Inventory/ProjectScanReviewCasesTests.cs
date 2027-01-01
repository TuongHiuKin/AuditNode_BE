using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static AuditNode.API.IntegrationTests.Inventory.ProjectScanImportTestData;

namespace AuditNode.API.IntegrationTests.Inventory;

/// <summary>
/// The review points of BE-170 that the approved baseline did not pin: the project label decides
/// what is "this project" and who owns an application code, the scan level input rules, a server
/// that already exists, the row limit before any database read, concurrent applies and the query
/// count. Every case seeds its own owner.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ProjectScanReviewCasesTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    // ---------------- 1. The project label decides what is missing ----------------

    [Fact]
    public async Task Missing_ports_follow_the_project_label_and_only_the_scanned_server()
    {
        var owner = NewUser("scan-missing-rules");
        var datacenterId = await SeedDatacenterAsync(factory, owner);
        var scannedServer = await SeedServerAsync(factory, owner, datacenterId, "billing-host", "10.41.1.10");
        var otherServer = await SeedServerAsync(factory, owner, datacenterId, "billing-host-2", "10.41.1.11");

        var euApp = await SeedApplicationAsync(factory, owner, "BILLING-EU-API", "Billing EU API");
        var euLabel = await SeedLabelAsync(factory, owner, "project", "billing-eu");
        await LinkLabelAsync(factory, owner, euApp, euLabel);
        await SeedPortAsync(factory, owner, scannedServer, euApp, 7000);

        var oldApp = await SeedApplicationAsync(factory, owner, "BILLING-OLD", "Billing Old");
        var billingLabel = await SeedLabelAsync(factory, owner, "project", "billing");
        await LinkLabelAsync(factory, owner, oldApp, billingLabel);
        await SeedPortAsync(factory, owner, scannedServer, oldApp, 3000);
        await SeedPortAsync(factory, owner, otherServer, oldApp, 4000);

        using var client = await ClientAsync(factory, owner);
        var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.1.10",
            Service("api", [Port(8080)]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        CanApply(preview).Should().BeTrue();
        var missing = Items(preview, "missing").Should().ContainSingle(
            "only the billing project's ports on the scanned server are missing").Subject;
        TextOf(missing, "appCode").Should().Be("BILLING-OLD");
        missing.GetProperty("number").GetInt32().Should().Be(3000);
        TextOf(missing, "ipAddress").Should().Be("10.41.1.10");
    }

    // ---------------- 2. One code, two projects / takeover ----------------

    [Fact]
    public async Task An_application_code_that_belongs_to_another_project_is_a_conflict()
    {
        var owner = NewUser("scan-otherapp");
        await SeedDatacenterAsync(factory, owner);
        var appId = await SeedApplicationAsync(factory, owner, "A-B-C", "Existing App");
        var labelId = await SeedLabelAsync(factory, owner, "project", "a-b");
        await LinkLabelAsync(factory, owner, appId, labelId);
        using var client = await ClientAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);
        var body = ScanBody("a", "Production", "Payments", "billing-host", "10.41.2.10",
            Service("b-c", [Port(8080)]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        CanApply(preview).Should().BeFalse();
        var application = SingleApplication(preview, "A-B-C");
        StateOf(application).Should().Be(ConflictState);
        ConflictMessage(application).Should().NotBeNullOrWhiteSpace();

        var response = await client.PostAsJsonAsync(ScanPath, body);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before);
        (await ReadApplicationsAsync(factory, owner)).Should().ContainSingle().Which.Id.Should().Be(appId);
    }

    [Fact]
    public async Task An_application_without_a_project_label_is_taken_over_and_labelled()
    {
        var owner = NewUser("scan-takeover");
        await SeedDatacenterAsync(factory, owner);
        var appId = await SeedApplicationAsync(factory, owner, "A-B-C", "Legacy App", "Core");
        var tierId = await SeedLabelAsync(factory, owner, "tier", "gold");
        await LinkLabelAsync(factory, owner, appId, tierId);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody("a", "Production", "Payments", "billing-host", "10.41.2.20",
            Service("b-c", [Port(8080)]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        CanApply(preview).Should().BeTrue();
        var application = SingleApplication(preview, "A-B-C");
        StateOf(application).Should().Be(UnchangedState);
        TextOf(application, "appName").Should().Be("Legacy App");

        var applied = await PostOkAsync(client, ScanPath, body);

        StateOf(SingleApplication(applied, "A-B-C")).Should().Be(UnchangedState);
        var stored = (await ReadApplicationsAsync(factory, owner)).Should().ContainSingle().Subject;
        stored.Id.Should().Be(appId);
        stored.AppName.Should().Be("Legacy App", "a takeover keeps the stored name");
        stored.OwnerTeam.Should().Be("Core", "a takeover keeps the stored team");
        var labels = await ReadApplicationLabelsAsync(factory, appId);
        labels.Should().ContainSingle(label => label.Key == "tier" && label.Value == "gold");
        var projectLabel = labels.Should().ContainSingle(
            label => label.Key == "project" && label.Value.Equals("a", StringComparison.OrdinalIgnoreCase)).Subject;
        projectLabel.Kind.Should().Be("business");

        // Case-insensitive code and label value: project "A" with service "B-C" is the same project and code.
        var cased = ScanBody("A", "Production", "Payments", "billing-host", "10.41.2.20",
            Service("B-C", [Port(8080)]));
        var casedApplied = await PostOkAsync(client, ScanPath, cased);

        CanApply(casedApplied).Should().BeTrue();
        StateOf(SingleApplication(casedApplied, "A-B-C")).Should().Be(UnchangedState);
        var afterLabels = await ReadApplicationLabelsAsync(factory, appId);
        afterLabels.Should().HaveCount(2, "the existing project label is reused, not duplicated");
        afterLabels.Single(label => label.Key == "project").LabelId.Should().Be(projectLabel.LabelId);
    }

    // ---------------- 3. Duplicate input and two services on one port ----------------

    [Fact]
    public async Task Repeated_services_and_duplicate_ports_inside_one_service_are_refused_with_the_service_name()
    {
        var owner = NewUser("scan-dups");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);

        var repeated = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.3.10",
            Service("api", [Port(8080)]), Service("API", [Port(9090)]));
        var repeatedResponse = await client.PostAsJsonAsync(PreviewPath, repeated);
        repeatedResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a service name repeated in one scan is refused");
        (await repeatedResponse.Content.ReadAsStringAsync()).Should().Contain("API",
            "the 400 names the repeated service");

        var samePort = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.3.11",
            Service("worker", [Port(7000), Port(7000)]));
        var samePortResponse = await client.PostAsJsonAsync(ScanPath, samePort);
        samePortResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the same port twice in one service is refused");
        (await samePortResponse.Content.ReadAsStringAsync()).Should().Contain("worker",
            "the 400 names the service");

        (await ReadSnapshotAsync(factory, owner)).Should().Be(before);
    }

    [Fact]
    public async Task Two_services_on_the_same_port_are_a_conflict()
    {
        var owner = NewUser("scan-sameport");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);
        var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.3.20",
            Service("api", [Port(8080)]), Service("web", [Port(8080)]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        CanApply(preview).Should().BeFalse();
        Items(preview, "ports").Should().OnlyContain(port => StateOf(port) == ConflictState);
        foreach (var port in Items(preview, "ports"))
            ConflictMessage(port).Should().NotBeNullOrWhiteSpace();

        var response = await client.PostAsJsonAsync(ScanPath, body);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before);
    }

    // ---------------- 4. dependsOn rules ----------------

    [Fact]
    public async Task DependsOn_validation_names_the_services_and_duplicate_entries_count_once()
    {
        // Unknown destination service.
        var unknownOwner = NewUser("scan-dep-unknown");
        await SeedDatacenterAsync(factory, unknownOwner);
        using (var client = await ClientAsync(factory, unknownOwner))
        {
            var body = ScanBody("billing", "Production", "Payments", "host", "10.41.4.10",
                Service("api", [Port(8080)], DependsOn("db", 5432)));
            var response = await client.PostAsJsonAsync(PreviewPath, body);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("api").And.Contain("db");
        }

        // A port the destination service does not list.
        var missPortOwner = NewUser("scan-dep-port");
        await SeedDatacenterAsync(factory, missPortOwner);
        using (var client = await ClientAsync(factory, missPortOwner))
        {
            var body = ScanBody("billing", "Production", "Payments", "host", "10.41.4.11",
                Service("api", [Port(8080)], DependsOn("db", 6000)),
                Service("db", [Port(5432)]));
            var response = await client.PostAsJsonAsync(PreviewPath, body);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("api").And.Contain("db").And.Contain("6000");
        }

        // A service depending on itself follows the existing dependency rule: refused.
        var selfOwner = NewUser("scan-dep-self");
        await SeedDatacenterAsync(factory, selfOwner);
        using (var client = await ClientAsync(factory, selfOwner))
        {
            var body = ScanBody("billing", "Production", "Payments", "host", "10.41.4.12",
                Service("api", [Port(8080)], DependsOn("api", 8080)));
            var response = await client.PostAsJsonAsync(ScanPath, body);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("api");
        }

        // The same dependency twice counts once.
        var dupOwner = NewUser("scan-dep-dup");
        await SeedDatacenterAsync(factory, dupOwner);
        using (var client = await ClientAsync(factory, dupOwner))
        {
            var body = ScanBody("billing", "Production", "Payments", "host", "10.41.4.13",
                Service("api", [Port(8080)], DependsOn("db", 5432), DependsOn("db", 5432)),
                Service("db", [Port(5432)]));
            var preview = await PostOkAsync(client, PreviewPath, body);
            CanApply(preview).Should().BeTrue();
            Items(preview, "dependencies").Should().ContainSingle();

            var applied = await PostOkAsync(client, ScanPath, body);
            Items(applied, "dependencies").Should().ContainSingle();
            (await ReadDependenciesAsync(factory, dupOwner)).Should().ContainSingle();
            (await ReadTopologyVersionAsync(factory, dupOwner)).Should().Be(1);
        }
    }

    // ---------------- 5. Existing server and protocol conflict ----------------

    [Fact]
    public async Task An_existing_server_keeps_its_stored_values()
    {
        var owner = NewUser("scan-serverkeep");
        var datacenterId = await SeedDatacenterAsync(factory, owner);
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, DatacenterId = datacenterId, Hostname = "old-host",
            IpAddress = "10.41.5.10", OsType = "Linux", Environment = "Staging", Status = "Active"
        };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            database.Servers.Add(server);
            await database.SaveChangesAsync();
        }
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody("billing", "Production", "Payments", "new-host", "10.41.5.10",
            Service("api", [Port(8080)]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        var previewServer = SingleServer(preview, "10.41.5.10");
        StateOf(previewServer).Should().Be(UnchangedState);
        TextOf(previewServer, "hostname").Should().Be("old-host", "the answer shows the stored hostname");

        var applied = await PostOkAsync(client, ScanPath, body);

        StateOf(SingleServer(applied, "10.41.5.10")).Should().Be(UnchangedState);
        var stored = (await ReadServersAsync(factory, owner)).Should().ContainSingle().Subject;
        stored.Id.Should().Be(server.Id);
        stored.Hostname.Should().Be("old-host");
        stored.Environment.Should().Be("Staging");
    }

    [Fact]
    public async Task A_port_of_the_same_application_with_another_protocol_is_a_conflict()
    {
        var owner = NewUser("scan-protoconflict");
        var datacenterId = await SeedDatacenterAsync(factory, owner);
        var serverId = await SeedServerAsync(factory, owner, datacenterId, "billing-host", "10.41.5.20");
        var appId = await SeedApplicationAsync(factory, owner, "BILLING-API", "Billing API");
        var labelId = await SeedLabelAsync(factory, owner, "project", "billing");
        await LinkLabelAsync(factory, owner, appId, labelId);
        var portId = await SeedPortAsync(factory, owner, serverId, appId, 8080, protocol: "TCP");
        using var client = await ClientAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);
        var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.5.20",
            Service("api", [Port(8080, protocol: "udp")]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        CanApply(preview).Should().BeFalse();
        StateOf(SingleApplication(preview, "BILLING-API")).Should().Be(UnchangedState);
        var port = SinglePort(preview, "BILLING-API", 8080);
        StateOf(port).Should().Be(ConflictState);
        ConflictMessage(port).Should().NotBeNullOrWhiteSpace();

        var response = await client.PostAsJsonAsync(ScanPath, body);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before);
        (await ReadPortAsync(factory, portId)).Protocol.Should().Be("TCP");
    }

    // ---------------- 6. Limits before any database read ----------------

    [Fact]
    public async Task The_row_limit_counts_services_ports_and_dependencies_before_any_database_read()
    {
        // No datacenter on purpose: a 400 naming the row limit proves the check runs before any read.
        var dependenciesOwner = NewUser("scan-limit-deps");
        using (var client = await ClientAsync(factory, dependenciesOwner))
        {
            var dependsOn = Enumerable.Range(0, 4_999)
                .Select(index => DependsOn("api", 8080 + index))
                .ToArray();
            var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.6.10",
                Service("api", [Port(8080)], dependsOn));
            var response = await client.PostAsJsonAsync(PreviewPath, body);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var text = await response.Content.ReadAsStringAsync();
            text.Should().Contain("5000", "the limit counts services, ports and dependencies together");
            text.Should().NotContain("datacenter");
        }

        // 2500 services with two ports each is 7500 rows.
        var portsOwner = NewUser("scan-limit-ports");
        using (var client = await ClientAsync(factory, portsOwner))
        {
            var services = Enumerable.Range(0, 2_500)
                .Select(index => Service($"svc{index}", [Port(8000 + index), Port(20000 + index)]))
                .ToArray();
            var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.6.11", services);
            var response = await client.PostAsJsonAsync(ScanPath, body);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("5000");
        }
    }

    [Theory]
    [InlineData(0, "TCP", "TCP", null)]
    [InlineData(70000, "TCP", "TCP", null)]
    [InlineData(8080, "", "TCP", null)]
    [InlineData(8080, "ABCDEFGHIJKLMNOPQRSTU", "TCP", null)]
    [InlineData(8080, "TCP", "ICMP", null)]
    [InlineData(8080, "TCP", "HTTP", "health")]
    public async Task Port_fields_follow_the_catalog_and_probe_validators(
        int number, string protocol, string kind, string? httpPath)
    {
        var owner = NewUser("scan-portrules");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);
        var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.6.20",
            Service("api", [new { number, protocol, probe = false, kind, httpPath }]));

        var response = await client.PostAsJsonAsync(PreviewPath, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before);
    }

    [Fact]
    public async Task An_http_path_longer_than_the_probe_limit_is_refused()
    {
        var owner = NewUser("scan-pathlimit");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.6.21",
            Service("api", [Port(8080, probe: true, kind: "HTTP", httpPath: "/" + new string('a', 500))]));

        var response = await client.PostAsJsonAsync(PreviewPath, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ---------------- 7. Two applies at once ----------------

    [Fact]
    public async Task Two_concurrent_applies_create_each_row_once()
    {
        for (var round = 0; round < 3; round++)
        {
            var owner = NewUser($"scan-race{round}");
            await SeedDatacenterAsync(factory, owner);
            var ipAddress = $"10.41.10.{round + 10}";
            var body = ScanBody("billing", "Production", "Payments", "billing-host", ipAddress,
                Service("api", [Port(8080)], DependsOn("db", 5432)),
                Service("db", [Port(5432)]));
            using var first = await ClientAsync(factory, owner);
            using var second = await ClientAsync(factory, owner);

            var responses = await Task.WhenAll(
                first.PostAsJsonAsync(ScanPath, body),
                second.PostAsJsonAsync(ScanPath, body));

            responses.Select(response => response.StatusCode).Should().OnlyContain(
                code => code == HttpStatusCode.OK,
                "the owner lock makes the second apply report unchanged instead of failing");
            var answers = new List<JsonElement>();
            foreach (var response in responses) answers.Add(await BodyAsync(response));
            answers.Select(answer => StateOf(SingleServer(answer, ipAddress)))
                .Should().BeEquivalentTo([NewState, UnchangedState]);

            (await ReadServersAsync(factory, owner)).Should().ContainSingle();
            var apps = await ReadApplicationsAsync(factory, owner);
            apps.Should().HaveCount(2);
            (await ReadPortsAsync(factory, owner)).Should().HaveCount(2);
            (await ReadDependenciesAsync(factory, owner)).Should().ContainSingle();
            (await ReadTopologyVersionAsync(factory, owner)).Should().Be(1);
            var apiLabels = await ReadApplicationLabelsAsync(factory, apps.Single(app => app.AppCode == "BILLING-API").Id);
            var dbLabels = await ReadApplicationLabelsAsync(factory, apps.Single(app => app.AppCode == "BILLING-DB").Id);
            apiLabels.Should().ContainSingle(label => label.Key == "project");
            dbLabels.Should().ContainSingle(label => label.Key == "project");
            apiLabels.Single().LabelId.Should().Be(dbLabels.Single().LabelId);
        }
    }

    // ---------------- 8. A missing datacenter ----------------

    [Theory]
    [InlineData(PreviewPath)]
    [InlineData(ScanPath)]
    public async Task An_owner_without_a_datacenter_is_refused_with_a_clear_400(string path)
    {
        var owner = NewUser("scan-nodc");
        using var client = await ClientAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);
        var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.8.10",
            Service("api", [Port(8080)]));

        var response = await client.PostAsJsonAsync(path, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await BodyAsync(response);
        problem.GetProperty("detail").GetString().Should().Contain("datacenter");
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before);
    }

    // ---------------- 9. Protocol case ----------------

    [Fact]
    public async Task Protocol_case_is_accepted_and_stored_and_answered_in_upper_case()
    {
        var owner = NewUser("scan-proto");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.41.7.10",
            Service("api", [Port(8080, protocol: "udp")]));

        var preview = await PostOkAsync(client, PreviewPath, body);
        TextOf(SinglePort(preview, "BILLING-API", 8080), "protocol").Should().Be("UDP");

        var applied = await PostOkAsync(client, ScanPath, body);
        TextOf(SinglePort(applied, "BILLING-API", 8080), "protocol").Should().Be("UDP");
        (await ReadPortsAsync(factory, owner)).Should().ContainSingle().Which.Protocol.Should().Be("UDP");
    }

    private static async Task<Guid> SeedLabelAsync(
        AuditNodeWebApplicationFactory factory,
        string owner,
        string key,
        string value,
        string kind = "business")
    {
        var label = new Label
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Key = key, Value = value, Kind = kind,
            IsProtected = false, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.Labels.Add(label);
        await database.SaveChangesAsync();
        return label.Id;
    }

    private static async Task LinkLabelAsync(
        AuditNodeWebApplicationFactory factory, string owner, Guid applicationId, Guid labelId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.ApplicationLabels.Add(new ApplicationLabel
        {
            OwnerUserId = owner, ApplicationId = applicationId, LabelId = labelId
        });
        await database.SaveChangesAsync();
    }
}

[Trait("Category", "ApiIntegration")]
public sealed class ProjectScanQueryCountTests(ProjectScanCountingFactory factory)
    : IClassFixture<ProjectScanCountingFactory>
{
    [Fact]
    public async Task Preview_query_count_does_not_grow_with_the_number_of_services()
    {
        var smallOwner = NewUser("scan-count-small");
        await SeedDatacenterAsync(factory, smallOwner);
        using var smallClient = await ClientAsync(factory, smallOwner);
        factory.Counter.Reset();
        await PostOkAsync(smallClient, PreviewPath, ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.41.9.10",
            Service("api", [Port(8080), Port(9090)])));
        var smallCount = factory.Counter.Count;

        var largeOwner = NewUser("scan-count-large");
        await SeedDatacenterAsync(factory, largeOwner);
        using var largeClient = await ClientAsync(factory, largeOwner);
        var services = Enumerable.Range(0, 10)
            .Select(index => Service($"svc{index}", [Port(8000 + index), Port(9000 + index)]))
            .ToArray();
        factory.Counter.Reset();
        await PostOkAsync(largeClient, PreviewPath, ScanBody(
            "billing", "Production", "Payments", "billing-host", "10.41.9.11", services));
        var largeCount = factory.Counter.Count;

        smallCount.Should().BeGreaterThan(0);
        largeCount.Should().Be(smallCount,
            "the scan reads the owner's catalog with a fixed number of queries, whatever the service count");
    }
}

public sealed class ProjectScanCountingFactory : AuditNodeWebApplicationFactory
{
    public ScanCommandCounter Counter { get; } = new();

    public ProjectScanCountingFactory()
        : base(TestDatabase.RequireConnectionString())
    {
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<AuditDbContext>();
            services.RemoveAll<DbContextOptions<AuditDbContext>>();
            services.AddDbContext<AuditDbContext>(options =>
                options.UseNpgsql(TestDatabase.RequireConnectionString()).AddInterceptors(Counter));
        });
    }
}

public sealed class ScanCommandCounter : DbCommandInterceptor
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Reset() => Interlocked.Exchange(ref _count, 0);

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Interlocked.Increment(ref _count);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Interlocked.Increment(ref _count);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Interlocked.Increment(ref _count);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return ValueTask.FromResult(result);
    }
}
