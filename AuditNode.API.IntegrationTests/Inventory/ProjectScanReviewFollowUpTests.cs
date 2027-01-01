using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Runtime;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using static AuditNode.API.IntegrationTests.Inventory.ProjectScanImportTestData;

namespace AuditNode.API.IntegrationTests.Inventory;

/// <summary>
/// The follow-up review points of BE-170: the application code limit, a unique violation from a
/// writer that does not hold the owner lock, a cancelled apply and the 2 MB body limit. Every
/// case seeds its own owner.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ProjectScanReviewFollowUpTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    // ---------------- 1. Application code length ----------------

    [Theory]
    [InlineData(PreviewPath)]
    [InlineData(ScanPath)]
    public async Task A_service_whose_application_code_exceeds_the_catalog_limit_is_refused_and_names_the_service(string path)
    {
        // No datacenter on purpose: the code length is checked before any database read.
        var owner = NewUser("scan-codelen");
        using var client = await ClientAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);
        var project = new string('p', 60);
        var serviceName = new string('s', 41);
        var body = ScanBody(project, "Production", "Payments", "billing-host", "10.45.1.10",
            Service(serviceName, [Port(8080)]));

        var response = await client.PostAsJsonAsync(path, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "project + '-' + service would be 102 characters, over the 100-character application code limit");
        var text = await response.Content.ReadAsStringAsync();
        text.Should().Contain(serviceName, "the 400 names the service");
        text.Should().NotContain("datacenter", "the check runs before any database read");
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before);
    }

    [Fact]
    public async Task An_application_code_of_exactly_the_catalog_limit_is_accepted()
    {
        var owner = NewUser("scan-codelen-ok");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var project = new string('p', 60);
        var serviceName = new string('s', 39);
        var expectedCode = $"{new string('P', 60)}-{new string('S', 39)}";
        expectedCode.Length.Should().Be(100);
        var body = ScanBody(project, "Production", "Payments", "billing-host", "10.45.1.20",
            Service(serviceName, [Port(8080)]));

        var preview = await PostOkAsync(client, PreviewPath, body);

        CanApply(preview).Should().BeTrue();
        var application = Items(preview, "applications").Should().ContainSingle().Subject;
        TextOf(application, "appCode").Should().Be(expectedCode);
        StateOf(application).Should().Be(NewState);
    }

    // ---------------- 4b. 5000 normal rows fit inside the 2 MB body limit ----------------

    [Fact]
    public async Task A_scan_of_5000_rows_fits_inside_the_two_megabyte_body_limit()
    {
        var owner = NewUser("scan-bodysize-ok");
        await SeedDatacenterAsync(factory, owner);
        using var client = await ClientAsync(factory, owner);
        var services = Enumerable.Range(0, 2_500)
            .Select(index => Service($"svc{index}", [Port(8000 + index)]))
            .ToArray();
        var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.45.2.10", services);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        bytes.Length.Should().BeLessThan(2 * 1024 * 1024, "5000 normal rows fit inside the 2 MB body limit");
        bytes.Length.Should().BeGreaterThan(100 * 1024, "the body is a realistic large scan, not a tiny payload");

        var answer = await PostOkAsync(client, ScanPath, body);

        CanApply(answer).Should().BeTrue();
        Items(answer, "applications").Should().HaveCount(2_500);
        Items(answer, "ports").Should().HaveCount(2_500);
    }
}

/// <summary>
/// Apply races: another writer inserts a row between the plan and the save, and a cancelled
/// apply. The interceptor fires inside the request's own SaveChanges and writes through a second
/// database context, so the collision is deterministic and not a timing guess.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ProjectScanRaceTests(ProjectScanRaceFactory factory)
    : IClassFixture<ProjectScanRaceFactory>
{
    [Fact]
    public async Task A_server_created_between_plan_and_save_is_replanned_and_the_scan_completes()
    {
        var owner = NewUser("scan-race-server");
        var datacenterId = await SeedDatacenterAsync(factory, owner);
        const string ip = "10.46.1.10";
        using var client = await ClientAsync(factory, owner);
        factory.Interceptor.Arm(
            context => context.ChangeTracker.Entries().Any(entry =>
                entry.State == EntityState.Added && entry.Entity is Server),
            async _ => await SeedServerAsync(factory, owner, datacenterId, "raced-host", ip));
        try
        {
            var body = ScanBody("billing", "Production", "Payments", "billing-host", ip,
                Service("api", [Port(8080)]));
            var response = await client.PostAsJsonAsync(ScanPath, body);

            response.StatusCode.Should().Be(HttpStatusCode.OK,
                "a unique violation is rolled back and planned once more in a new transaction");
            var answer = await BodyAsync(response);
            var server = SingleServer(answer, ip);
            StateOf(server).Should().Be(UnchangedState, "the new plan sees the row the other writer created");
            TextOf(server, "hostname").Should().Be("raced-host");
        }
        finally
        {
            factory.Interceptor.Disarm();
        }

        factory.Interceptor.Fired.Should().Be(1);
        (await ReadServersAsync(factory, owner)).Should().ContainSingle()
            .Which.Hostname.Should().Be("raced-host");
        (await ReadApplicationsAsync(factory, owner)).Should().ContainSingle()
            .Which.AppCode.Should().Be("BILLING-API");
        (await ReadPortsAsync(factory, owner)).Should().ContainSingle()
            .Which.PortNumber.Should().Be(8080);
        (await ReadTopologyVersionAsync(factory, owner)).Should().Be(0);
    }

    [Fact]
    public async Task A_port_taken_between_plan_and_save_is_replanned_into_a_conflict_and_nothing_is_saved()
    {
        var owner = NewUser("scan-race-port");
        var datacenterId = await SeedDatacenterAsync(factory, owner);
        var serverId = await SeedServerAsync(factory, owner, datacenterId, "billing-host", "10.46.2.10");
        var otherAppId = await SeedApplicationAsync(factory, owner, "OTHER-APP", "Other App");
        using var client = await ClientAsync(factory, owner);
        factory.Interceptor.Arm(
            context => context.ChangeTracker.Entries().Any(entry =>
                entry.State == EntityState.Added && entry.Entity is PortMapping),
            async _ => await SeedPortAsync(factory, owner, serverId, otherAppId, 8080));
        try
        {
            var body = ScanBody("billing", "Production", "Payments", "billing-host", "10.46.2.10",
                Service("api", [Port(8080)]));
            var response = await client.PostAsJsonAsync(ScanPath, body);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict,
                "the replanned answer sees the port conflict");
            var problem = await BodyAsync(response);
            problem.TryGetProperty("scan", out var scan).Should().BeTrue(
                "the 409 carries the scan answer under 'scan'");
            CanApply(scan).Should().BeFalse();
            var port = SinglePort(scan, "BILLING-API", 8080);
            StateOf(port).Should().Be(ConflictState);
            ConflictMessage(port).Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            factory.Interceptor.Disarm();
        }

        factory.Interceptor.Fired.Should().Be(1);
        (await ReadApplicationsAsync(factory, owner)).Should().ContainSingle()
            .Which.AppCode.Should().Be("OTHER-APP");
        var ports = await ReadPortsAsync(factory, owner);
        ports.Should().ContainSingle().Which.AppId.Should().Be(otherAppId);
        var snapshot = await ReadSnapshotAsync(factory, owner);
        snapshot.Applications.Should().Be(1);
        snapshot.PortMappings.Should().Be(1);
        snapshot.Labels.Should().Be(0);
        snapshot.ApplicationLabels.Should().Be(0);
        snapshot.OwnerStates.Should().Be(0);
        snapshot.TopologyVersion.Should().Be(0);
    }

    [Fact]
    public async Task A_second_unique_violation_answers_409_instead_of_500()
    {
        var owner = NewUser("scan-race-twice");
        var datacenterId = await SeedDatacenterAsync(factory, owner);
        var otherAppId = await SeedApplicationAsync(factory, owner, "OTHER-APP", "Other App");
        const string ip = "10.46.3.10";
        using var client = await ClientAsync(factory, owner);
        Guid? raceServerId = null;
        factory.Interceptor.Arm(
            context => context.ChangeTracker.Entries().Any(entry =>
                entry.State == EntityState.Added && (entry.Entity is Server || entry.Entity is PortMapping)),
            async _ =>
            {
                if (raceServerId is null)
                {
                    raceServerId = await SeedServerAsync(factory, owner, datacenterId, "raced-host", ip);
                }
                else
                {
                    await SeedPortAsync(factory, owner, raceServerId.Value, otherAppId, 8080);
                }
            });
        try
        {
            var body = ScanBody("billing", "Production", "Payments", "billing-host", ip,
                Service("api", [Port(8080)]));
            var response = await client.PostAsJsonAsync(ScanPath, body);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict,
                "a second unique violation answers 409, never 500");
            var problem = await BodyAsync(response);
            problem.GetProperty("status").GetInt32().Should().Be(409);
            problem.TryGetProperty("scan", out var scan).Should().BeTrue();
            CanApply(scan).Should().BeFalse();
        }
        finally
        {
            factory.Interceptor.Disarm();
        }

        factory.Interceptor.Fired.Should().Be(2);
        var servers = await ReadServersAsync(factory, owner);
        servers.Should().ContainSingle().Which.Id.Should().Be(raceServerId!.Value);
        (await ReadApplicationsAsync(factory, owner)).Should().ContainSingle()
            .Which.Id.Should().Be(otherAppId);
        (await ReadPortsAsync(factory, owner)).Should().ContainSingle()
            .Which.AppId.Should().Be(otherAppId);
        var snapshot = await ReadSnapshotAsync(factory, owner);
        snapshot.Applications.Should().Be(1);
        snapshot.PortMappings.Should().Be(1);
        snapshot.Labels.Should().Be(0, "the scan's label rows were rolled back with the cancelled transaction");
        snapshot.ApplicationLabels.Should().Be(0);
        snapshot.OwnerStates.Should().Be(0);
        snapshot.TopologyVersion.Should().Be(0);
    }

    // ---------------- 3. A cancelled apply ----------------

    [Fact]
    public async Task A_cancelled_apply_propagates_cancellation_without_saving_or_logging_an_error()
    {
        var owner = NewUser("scan-cancel");
        await SeedDatacenterAsync(factory, owner);
        var before = await ReadSnapshotAsync(factory, owner);
        var logger = new CapturingLogger<ProjectScanService>();
        using var cts = new CancellationTokenSource();
        factory.Interceptor.Arm(
            context => context.ChangeTracker.Entries().Any(entry =>
                entry.State == EntityState.Added && entry.Entity is Server),
            _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        try
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            var clock = TimeProvider.System;
            var service = new ProjectScanService(
                database,
                new FixedCurrentUser(owner),
                new OwnerLabelService(database, clock),
                new ProbeAddressAllowList(new RuntimeProbeOptions()),
                clock,
                logger);
            var request = new ProjectScanRequestDto
            {
                Project = "billing",
                Environment = "Production",
                OwnerTeam = "Payments",
                Server = new() { Hostname = "billing-host", IpAddress = "10.46.4.10" },
                Services =
                [
                    new()
                    {
                        Name = "api",
                        Ports = [new() { Number = 8080, Protocol = "TCP", Probe = false, Kind = "TCP" }]
                    }
                ]
            };

            Func<Task> apply = () => service.ApplyAsync(request, cts.Token);
            await apply.Should().ThrowAsync<OperationCanceledException>("a cancelled request is not a failure");
        }
        finally
        {
            factory.Interceptor.Disarm();
        }

        factory.Interceptor.Fired.Should().Be(1);
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error,
            "a cancellation is thrown on without an error log");
        (await ReadSnapshotAsync(factory, owner)).Should().Be(before,
            "the rollback ran on a fresh token: nothing is saved, not even the owner lock row");
    }
}

/// <summary>The 2 MB body limit is enforced by the web server, so this case needs a real Kestrel host.</summary>
[Trait("Category", "ApiIntegration")]
public sealed class ProjectScanBodyLimitTests(ProjectScanKestrelFixture fixture)
    : IClassFixture<ProjectScanKestrelFixture>
{
    [Theory]
    [InlineData(PreviewPath)]
    [InlineData(ScanPath)]
    public async Task A_body_larger_than_two_megabytes_is_refused_with_413(string path)
    {
        var owner = NewUser("scan-bodylimit");
        await SeedDatacenterAsync(fixture.Factory, owner);
        using var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await fixture.Factory.CreateTokenAsync(owner));
        var body = $$"""
            {"project":"billing","environment":"Production","ownerTeam":"{{new string('x', 2 * 1024 * 1024)}}","server":{"hostname":"billing-host","ipAddress":"10.46.5.10"},"services":[{"name":"api","ports":[{"number":8080,"protocol":"TCP","probe":false,"kind":"TCP"}],"dependsOn":[]}]}
            """;

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge,
            "both scan routes accept at most 2 MB of body");
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        (await ReadSnapshotAsync(fixture.Factory, owner)).Should().Be(
            new CatalogSnapshot(1, 0, 0, 0, 0, 0, 0, 0, 0, 0), "an oversized body writes nothing");
    }
}

public sealed class ProjectScanRaceFactory : AuditNodeWebApplicationFactory
{
    public ProjectScanRaceInterceptor Interceptor { get; } = new();

    public ProjectScanRaceFactory()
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
                options.UseNpgsql(TestDatabase.RequireConnectionString()).AddInterceptors(Interceptor));
        });
    }
}

/// <summary>
/// Runs a test-provided write right before the scan's own SaveChanges. The write uses its own
/// database context and connection, so it commits while the scan is planning or saving.
/// </summary>
public sealed class ProjectScanRaceInterceptor : SaveChangesInterceptor
{
    private Func<DbContext, bool>? _predicate;
    private Func<DbContext, Task>? _action;
    private int _fired;
    private bool _suppress;

    public int Fired => Volatile.Read(ref _fired);

    public void Arm(Func<DbContext, bool> predicate, Func<DbContext, Task> action)
    {
        _fired = 0;
        _predicate = predicate;
        _action = action;
    }

    public void Disarm()
    {
        _predicate = null;
        _action = null;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var predicate = _predicate;
        var action = _action;
        var context = eventData.Context;
        if (_suppress || predicate is null || action is null || context is null || !predicate(context))
            return result;

        _suppress = true;
        try
        {
            Interlocked.Increment(ref _fired);
            await action(context);
        }
        finally
        {
            _suppress = false;
        }

        return result;
    }
}

/// <summary>
/// Builds the API on a real Kestrel port so the web server enforces the 2 MB request size limit;
/// the in-memory TestServer does not implement the body size feature.
/// </summary>
public sealed class ProjectScanKestrelFactory : AuditNodeWebApplicationFactory
{
    public ProjectScanKestrelFactory()
        : base(TestDatabase.RequireConnectionString())
    {
        UseKestrel(0);
    }
}

public sealed class ProjectScanKestrelFixture : IAsyncLifetime
{
    public ProjectScanKestrelFactory Factory { get; } = new();

    public async Task InitializeAsync()
    {
        await TestDatabase.MigrateAsync(TestDatabase.RequireConnectionString());
        _ = Factory.Services;
    }

    public Task DisposeAsync() => ((IAsyncLifetime)Factory).DisposeAsync();
}

internal sealed class FixedCurrentUser(string? userId) : ICurrentUserService
{
    public string? UserId { get; } = userId;
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception)));
}
