using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AuditNode.API.IntegrationTests.Admin;

/// <summary>
/// The installation overview for administrators on PostgreSQL, read through HTTP with real
/// sign-in: every figure over the data of two owners, zeros on an empty installation, a locked
/// administrator in both user figures, a port with monitoring switched off in the total only,
/// the port states adding up to the monitored ports, the answer carrying no names or ids, and
/// the access rights of the route.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class AdminOverviewHttpTests(RealIdentityAdminFactory factory)
    : IClassFixture<RealIdentityAdminFactory>
{
    private const string Overview = "/api/v1/admin/overview";

    // ---------------- every figure over two owners ----------------

    [Fact]
    public async Task Every_figure_counts_the_rows_of_two_owners()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-two-actor", systemAdmin: true);
        var firstOwner = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-two-first");
        var secondOwner = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-two-second");
        using var client = await SignInAsync(actor);

        var before = await ReadOverviewAsync(client);

        await SeedCatalogAsync(
            firstOwner.Id,
            datacenters: 2, servers: 3, applications: 2, externalServices: 1,
            internalDependencies: 1, externalDependencies: 1,
            ports: [(true, ProbeStatuses.Up), (true, ProbeStatuses.Down), (false, ProbeStatuses.Up), (true, ProbeStatuses.Unknown)]);
        await SeedCatalogAsync(
            secondOwner.Id,
            datacenters: 1, servers: 2, applications: 2, externalServices: 2,
            internalDependencies: 1, externalDependencies: 0,
            ports: [(true, null), (false, null)]);

        var after = await ReadOverviewAsync(client);

        Delta(before.Users.Total, after.Users.Total).Should().Be(0,
            "both owners were created before the baseline");
        Delta(before.Users.Administrators, after.Users.Administrators).Should().Be(0);
        Delta(before.Users.Locked, after.Users.Locked).Should().Be(0);

        Delta(before.Catalog.Datacenters, after.Catalog.Datacenters).Should().Be(3);
        Delta(before.Catalog.Servers, after.Catalog.Servers).Should().Be(5);
        Delta(before.Catalog.Applications, after.Catalog.Applications).Should().Be(4);
        Delta(before.Catalog.ExternalServices, after.Catalog.ExternalServices).Should().Be(3);
        Delta(before.Catalog.Dependencies, after.Catalog.Dependencies).Should().Be(3);

        Delta(before.Ports.Total, after.Ports.Total).Should().Be(6);
        Delta(before.Ports.Monitored, after.Ports.Monitored).Should().Be(4);
        Delta(before.Ports.Up, after.Ports.Up).Should().Be(1);
        Delta(before.Ports.Down, after.Ports.Down).Should().Be(1);
        Delta(before.Ports.Unknown, after.Ports.Unknown).Should().Be(2);

        after.GeneratedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5),
            "the answer carries when it was generated");
    }

    // ---------------- zeros on an empty installation ----------------

    [Fact]
    public async Task An_empty_installation_reports_zero_catalog_and_port_figures()
    {
        await using var database = await TemporaryDatabase.CreateAsync();
        await database.MigrateAsync();
        using var fresh = new RealIdentityOn(database.ConnectionString);
        await fresh.InitializeAsync();

        var token = await fresh.CreateTokenAsync("overview-empty-admin", systemAdmin: true);
        using var client = fresh.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var figures = await ReadOverviewAsync(client);

        figures.Users.Should().Be(new UserFigures(Total: 1, Administrators: 1, Locked: 0),
            "the only account is the administrator making the request");
        figures.Catalog.Should().Be(new CatalogFigures(0, 0, 0, 0, 0));
        figures.Ports.Should().Be(new PortFigures(0, 0, 0, 0, 0));
        figures.GeneratedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
    }

    // ---------------- a locked administrator ----------------

    [Fact]
    public async Task A_locked_administrator_counts_in_both_administrator_and_locked_figures()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-locked-actor", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var before = await ReadOverviewAsync(client);

        await AdminUserTestData.CreateAccountAsync(
            factory.Services, "overview-locked-admin", systemAdmin: true, enabled: false);
        await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-locked-user", enabled: false);

        var after = await ReadOverviewAsync(client);

        Delta(before.Users.Total, after.Users.Total).Should().Be(2,
            "a locked account is still a user");
        Delta(before.Users.Administrators, after.Users.Administrators).Should().Be(1,
            "the locked administrator still holds the role");
        Delta(before.Users.Locked, after.Users.Locked).Should().Be(2,
            "both locked accounts count as locked");
    }

    // ---------------- monitoring switched off ----------------

    [Fact]
    public async Task A_port_with_monitoring_switched_off_counts_in_total_only_even_with_an_old_result()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-off-actor", systemAdmin: true);
        var owner = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-off-owner");
        using var client = await SignInAsync(actor);

        var before = await ReadOverviewAsync(client);

        await SeedCatalogAsync(
            owner.Id,
            datacenters: 1, servers: 1, applications: 1, externalServices: 0,
            internalDependencies: 0, externalDependencies: 0,
            ports: [(false, ProbeStatuses.Up)]);

        var after = await ReadOverviewAsync(client);

        Delta(before.Ports.Total, after.Ports.Total).Should().Be(1);
        Delta(before.Ports.Monitored, after.Ports.Monitored).Should().Be(0,
            "a port whose monitoring is switched off is not monitored");
        Delta(before.Ports.Up, after.Ports.Up).Should().Be(0,
            "an old result of a port that is no longer monitored is not counted");
        Delta(before.Ports.Down, after.Ports.Down).Should().Be(0);
        Delta(before.Ports.Unknown, after.Ports.Unknown).Should().Be(0);
    }

    // ---------------- the port states add up ----------------

    [Fact]
    public async Task Up_down_and_unknown_add_up_to_the_monitored_ports()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-sum-actor", systemAdmin: true);
        var firstOwner = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-sum-first");
        var secondOwner = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-sum-second");
        using var client = await SignInAsync(actor);

        await SeedCatalogAsync(
            firstOwner.Id,
            datacenters: 1, servers: 2, applications: 2, externalServices: 0,
            internalDependencies: 0, externalDependencies: 0,
            ports: [(true, ProbeStatuses.Up), (true, ProbeStatuses.Down), (true, null), (false, ProbeStatuses.Down)]);
        await SeedCatalogAsync(
            secondOwner.Id,
            datacenters: 1, servers: 1, applications: 1, externalServices: 0,
            internalDependencies: 0, externalDependencies: 0,
            ports: [(true, ProbeStatuses.Unknown), (true, ProbeStatuses.Up)]);

        var figures = await ReadOverviewAsync(client);

        figures.Ports.Monitored.Should().BeGreaterThan(0);
        (figures.Ports.Up + figures.Ports.Down + figures.Ports.Unknown).Should().Be(
            figures.Ports.Monitored,
            "the three states split exactly the monitored ports");
        figures.Ports.Up.Should().BeGreaterThanOrEqualTo(2);
        figures.Ports.Down.Should().BeGreaterThanOrEqualTo(1);
        figures.Ports.Unknown.Should().BeGreaterThanOrEqualTo(2);
    }

    // ---------------- only figures ----------------

    [Fact]
    public async Task The_answer_carries_only_figures_and_names_nothing_it_counts()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-shape-actor", systemAdmin: true);
        var owner = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-shape-owner");
        using var client = await SignInAsync(actor);
        var marker = $"ov{Guid.NewGuid():N}"[..20];

        await SeedCatalogAsync(
            owner.Id,
            datacenters: 1, servers: 1, applications: 2, externalServices: 1,
            internalDependencies: 1, externalDependencies: 0,
            ports: [(true, ProbeStatuses.Up)],
            marker: marker,
            hostname: $"{marker}-host",
            ipAddress: "10.77.88.99");

        var response = await client.GetAsync(Overview);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the overview answers an administrator: {0}", body);

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        PropertyNames(root).Should().BeEquivalentTo(new[] { "users", "catalog", "ports", "generatedAt" });
        PropertyNames(root.GetProperty("users")).Should().BeEquivalentTo(new[] { "total", "administrators", "locked" });
        PropertyNames(root.GetProperty("catalog")).Should().BeEquivalentTo(
            new[] { "datacenters", "servers", "applications", "externalServices", "dependencies" });
        PropertyNames(root.GetProperty("ports")).Should().BeEquivalentTo(
            new[] { "total", "monitored", "up", "down", "unknown" });

        var forbidden = new[]
        {
            marker,
            owner.Id,
            owner.Username,
            owner.Email ?? string.Empty,
            "10.77.88.99",
        };
        forbidden.Should().NotContain(value => value.Length > 0 && body.Contains(value, StringComparison.OrdinalIgnoreCase),
            "the overview carries figures only, never a name, an address or an id of the data it counts");
    }

    // ---------------- only the read verb ----------------

    [Fact]
    public async Task Write_verbs_on_the_overview_route_change_nothing()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-readonly-actor", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var before = await ReadOverviewAsync(client);

        var post = await client.PostAsJsonAsync(Overview, new { users = 99 });
        var put = await client.PutAsJsonAsync(Overview, new { users = 99 });
        var patch = await client.PatchAsJsonAsync(Overview, new { users = 99 });
        var delete = await client.DeleteAsync(Overview);

        new[] { post, put, patch, delete }.Should().OnlyContain(response => !response.IsSuccessStatusCode);
        var after = await ReadOverviewAsync(client);
        after.Users.Should().Be(before.Users, "no write verb on the route may change a figure");
        after.Catalog.Should().Be(before.Catalog, "no write verb on the route may change a figure");
        after.Ports.Should().Be(before.Ports, "no write verb on the route may change a figure");
    }

    // ---------------- rights ----------------

    [Fact]
    public async Task A_user_without_the_administrator_role_gets_forbidden()
    {
        var user = await AdminUserTestData.CreateAccountAsync(factory.Services, "overview-denied");
        using var client = await SignInAsync(user);

        var response = await client.GetAsync(Overview);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_request_without_a_token_is_unauthorized()
    {
        using var client = factory.CreateHttpsClient();

        var response = await client.GetAsync(Overview);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---------------- helpers ----------------

    private static int Delta(int before, int after) => after - before;

    private static IReadOnlyList<string> PropertyNames(JsonElement element) =>
        element.EnumerateObject().Select(property => property.Name).ToList();

    private async Task<HttpClient> SignInAsync(TestAccount account)
    {
        var client = factory.CreateHttpsClient();
        using var content = JsonContent.Create(new { username = account.Username, password = AdminUserTestData.Password });
        var response = await client.PostAsync("/api/v1/auth/login", content);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "signing in is how every test in this class obtains a token");
        var token = (await ReadJsonAsync(response)).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<OverviewFigures> ReadOverviewAsync(HttpClient client)
    {
        var response = await client.GetAsync(Overview);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the overview answers an administrator: {0}", body);
        return ParseOverview(body);
    }

    private static OverviewFigures ParseOverview(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var users = root.GetProperty("users");
        var catalog = root.GetProperty("catalog");
        var ports = root.GetProperty("ports");

        var generatedAt = DateTimeOffset.Parse(
            root.GetProperty("generatedAt").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        return new OverviewFigures(
            new UserFigures(
                users.GetProperty("total").GetInt32(),
                users.GetProperty("administrators").GetInt32(),
                users.GetProperty("locked").GetInt32()),
            new CatalogFigures(
                catalog.GetProperty("datacenters").GetInt32(),
                catalog.GetProperty("servers").GetInt32(),
                catalog.GetProperty("applications").GetInt32(),
                catalog.GetProperty("externalServices").GetInt32(),
                catalog.GetProperty("dependencies").GetInt32()),
            new PortFigures(
                ports.GetProperty("total").GetInt32(),
                ports.GetProperty("monitored").GetInt32(),
                ports.GetProperty("up").GetInt32(),
                ports.GetProperty("down").GetInt32(),
                ports.GetProperty("unknown").GetInt32()),
            generatedAt);
    }

    private async Task<SeededCatalog> SeedCatalogAsync(
        string ownerId,
        int datacenters,
        int servers,
        int applications,
        int externalServices,
        int internalDependencies,
        int externalDependencies,
        IReadOnlyList<(bool ProbeEnabled, string? Status)> ports,
        string marker = "overview",
        string? hostname = null,
        string? ipAddress = null)
    {
        var datacenterRows = Enumerable.Range(0, datacenters).Select(index => new Datacenter
        {
            Id = Guid.NewGuid(),
            OwnerUserId = ownerId,
            Name = $"{marker}-dc-{index}",
            Location = $"{marker}-location-{index}",
        }).ToList();

        var serverRows = Enumerable.Range(0, servers).Select(index => new Server
        {
            Id = Guid.NewGuid(),
            OwnerUserId = ownerId,
            DatacenterId = datacenterRows[index % datacenterRows.Count].Id,
            IpAddress = ipAddress is not null && servers == 1 ? ipAddress : $"10.0.0.{index + 1}",
            Hostname = hostname is not null && servers == 1 ? hostname : $"{marker}-host-{index}",
            OsType = "Linux",
            Environment = "Test",
            Status = "Active",
        }).ToList();

        var applicationRows = Enumerable.Range(0, applications).Select(index => new AuditNode.Domain.Entities.Application
        {
            Id = Guid.NewGuid(),
            OwnerUserId = ownerId,
            AppCode = $"{marker}-APP-{index}",
            AppName = $"{marker}-app-{index}",
            OwnerTeam = "overview-team",
            Risk = "LOW",
            TechStack = "dotnet",
        }).ToList();

        var externalRows = Enumerable.Range(0, externalServices).Select(index => new ExternalService
        {
            Id = Guid.NewGuid(),
            OwnerUserId = ownerId,
            Name = $"{marker}-ext-{index}",
            Kind = "SaaS",
            Environment = "Test",
        }).ToList();

        var portRows = ports.Select((spec, index) => new PortMapping
        {
            Id = Guid.NewGuid(),
            OwnerUserId = ownerId,
            ServerId = serverRows[index % serverRows.Count].Id,
            AppId = applicationRows[index % applicationRows.Count].Id,
            PortNumber = 8000 + index,
            Protocol = "TCP",
            ProbeEnabled = spec.ProbeEnabled,
            ProbeKind = ProbeKinds.Tcp,
        }).ToList();

        var probeRows = ports
            .Select((spec, index) => (spec, index))
            .Where(item => item.spec.Status is not null)
            .Select(item => new ProbeResult
            {
                Id = Guid.NewGuid(),
                PortMappingId = portRows[item.index].Id,
                Status = item.spec.Status!,
                LatencyMs = item.spec.Status == ProbeStatuses.Up ? 12 : null,
                CheckedAt = DateTime.UtcNow.AddMinutes(-30),
                ChangedAt = DateTime.UtcNow.AddMinutes(-30),
            }).ToList();

        var dependencies = new List<AppDependency>();
        for (var index = 0; index < internalDependencies; index++)
        {
            dependencies.Add(new AppDependency
            {
                Id = Guid.NewGuid(),
                OwnerUserId = ownerId,
                SourceAppId = applicationRows[(index + 1) % applicationRows.Count].Id,
                DestAppId = applicationRows[index % applicationRows.Count].Id,
                DestPortId = portRows[index % portRows.Count].Id,
                ConnectionType = "Automatic",
                CreatedAt = DateTime.UtcNow,
            });
        }
        for (var index = 0; index < externalDependencies; index++)
        {
            dependencies.Add(new AppDependency
            {
                Id = Guid.NewGuid(),
                OwnerUserId = ownerId,
                SourceAppId = applicationRows[0].Id,
                ExternalServiceId = externalRows[index % externalRows.Count].Id,
                ConnectionType = "Automatic",
                CreatedAt = DateTime.UtcNow,
            });
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.AddRange(datacenterRows);
        database.AddRange(serverRows);
        database.AddRange(applicationRows);
        database.AddRange(externalRows);
        database.AddRange(portRows);
        database.AddRange(probeRows);
        database.AddRange(dependencies);
        await database.SaveChangesAsync();

        return new SeededCatalog(
            datacenterRows.Select(row => row.Id).ToList(),
            serverRows.Select(row => row.Id).ToList(),
            applicationRows.Select(row => row.Id).ToList(),
            externalRows.Select(row => row.Id).ToList(),
            portRows.Select(row => row.Id).ToList());
    }

    private sealed record OverviewFigures(
        UserFigures Users,
        CatalogFigures Catalog,
        PortFigures Ports,
        DateTimeOffset GeneratedAt);

    private sealed record UserFigures(int Total, int Administrators, int Locked);

    private sealed record CatalogFigures(
        int Datacenters,
        int Servers,
        int Applications,
        int ExternalServices,
        int Dependencies);

    private sealed record PortFigures(int Total, int Monitored, int Up, int Down, int Unknown);

    private sealed record SeededCatalog(
        List<Guid> DatacenterIds,
        List<Guid> ServerIds,
        List<Guid> ApplicationIds,
        List<Guid> ExternalServiceIds,
        List<Guid> PortMappingIds);

    /// <summary>
    /// The API host with the real identity services behind the admin routes, pointed at the
    /// disposable database this test created for itself.
    /// </summary>
    private sealed class RealIdentityOn(string connectionString) : AuditNodeWebApplicationFactory(connectionString)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("RateLimiting:AuthPermitLimit", RealIdentityAdminFactory.AuthPermitLimit.ToString(CultureInfo.InvariantCulture));
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IIdentityAuthService>(provider => provider.GetRequiredService<IdentityAuthService>());
                services.AddScoped<IIdentityAdminService>(provider => provider.GetRequiredService<IdentityAuthService>());
            });
        }
    }

    /// <summary>An empty database, created and dropped by the test that uses it.</summary>
    private sealed class TemporaryDatabase : IAsyncDisposable
    {
        private readonly string _adminConnectionString;

        private TemporaryDatabase(string name, string connectionString, string adminConnectionString)
        {
            Name = name;
            ConnectionString = connectionString;
            _adminConnectionString = adminConnectionString;
        }

        private string Name { get; }
        public string ConnectionString { get; }

        public static async Task<TemporaryDatabase> CreateAsync()
        {
            var baseConnectionString = TestDatabase.RequireConnectionString();
            var name = $"auditnode_overview_test_{Guid.NewGuid():N}";
            var admin = new NpgsqlConnectionStringBuilder(baseConnectionString) { Database = "postgres" };
            var target = new NpgsqlConnectionStringBuilder(baseConnectionString) { Database = name };

            await using var connection = new NpgsqlConnection(admin.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE {new NpgsqlCommandBuilder().QuoteIdentifier(name)}";
            await command.ExecuteNonQueryAsync();

            return new TemporaryDatabase(name, target.ConnectionString, admin.ConnectionString);
        }

        public async Task MigrateAsync()
        {
            await TestDatabase.MigrateAsync(ConnectionString);
        }

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            await using var connection = new NpgsqlConnection(_adminConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"DROP DATABASE {new NpgsqlCommandBuilder().QuoteIdentifier(Name)} WITH (FORCE)";
            await command.ExecuteNonQueryAsync();
        }
    }
}
