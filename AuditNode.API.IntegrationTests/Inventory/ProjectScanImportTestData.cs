using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AppEntity = AuditNode.Domain.Entities.Application;

namespace AuditNode.API.IntegrationTests.Inventory;

/// <summary>
/// Helpers for the project-scan tests: the two routes, the request and answer shapes the brief
/// names, an owner seed for each case and readers for the rows a scan writes. Every test seeds
/// its own owner, so the shared database cannot leak between tests.
/// </summary>
internal static class ProjectScanImportTestData
{
    public const string PreviewPath = "/api/v1/inventory/scan/preview";
    public const string ScanPath = "/api/v1/inventory/scan";

    public const string NewState = "new";
    public const string UnchangedState = "unchanged";
    public const string ConflictState = "conflict";

    public static string NewUser(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    public static async Task<HttpClient> ClientAsync(AuditNodeWebApplicationFactory factory, string userId)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.CreateTokenAsync(userId));
        return client;
    }

    // ---------------- Request shapes ----------------

    public static object ScanBody(
        string project,
        string environment,
        string ownerTeam,
        string hostname,
        string ipAddress,
        params object[] services) =>
        new { project, environment, ownerTeam, server = new { hostname, ipAddress }, services };

    public static object Service(string name, object[] ports, params object[] dependsOn) =>
        new { name, ports, dependsOn };

    public static object Port(
        int number,
        string protocol = "TCP",
        bool probe = false,
        string kind = ProbeKinds.Tcp,
        string? httpPath = null) =>
        new { number, protocol, probe, kind, httpPath };

    public static object DependsOn(string service, int port) => new { service, port };

    // ---------------- Response helpers ----------------

    public static async Task<JsonElement> PostOkAsync(HttpClient client, string path, object body)
    {
        var response = await client.PostAsJsonAsync(path, body);
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"POST {path} answers 200 for a valid scan");
        return await BodyAsync(response);
    }

    public static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        text.Should().NotBeNullOrWhiteSpace("a response body was expected");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    public static JsonElement[] Items(JsonElement answer, string list)
    {
        answer.TryGetProperty(list, out var value)
            .Should().BeTrue($"the scan answer carries the '{list}' list");
        value.ValueKind.Should().Be(JsonValueKind.Array, $"'{list}' must be a JSON array");
        return value.EnumerateArray().ToArray();
    }

    public static bool CanApply(JsonElement answer) => answer.GetProperty("canApply").GetBoolean();

    public static JsonElement SingleServer(JsonElement answer, string ipAddress) =>
        Items(answer, "servers").Should().ContainSingle(
                item => item.GetProperty("ipAddress").GetString() == ipAddress,
                $"the scan answer lists the server {ipAddress} once")
            .Subject;

    public static JsonElement SingleApplication(JsonElement answer, string appCode) =>
        Items(answer, "applications").Should().ContainSingle(
                item => item.GetProperty("appCode").GetString() == appCode,
                $"the scan answer lists the application {appCode} once")
            .Subject;

    public static JsonElement SinglePort(JsonElement answer, string appCode, int number) =>
        Items(answer, "ports").Should().ContainSingle(
                item => item.GetProperty("appCode").GetString() == appCode &&
                        item.GetProperty("number").GetInt32() == number,
                $"the scan answer lists the port {appCode}:{number} once")
            .Subject;

    public static JsonElement SingleDependency(
        JsonElement answer, string sourceAppCode, string destAppCode, int port) =>
        Items(answer, "dependencies").Should().ContainSingle(
                item => item.GetProperty("sourceAppCode").GetString() == sourceAppCode &&
                        item.GetProperty("destAppCode").GetString() == destAppCode &&
                        item.GetProperty("port").GetInt32() == port,
                $"the scan answer lists the dependency {sourceAppCode} -> {destAppCode}:{port} once")
            .Subject;

    public static JsonElement SingleMissing(JsonElement answer, string appCode, int number) =>
        Items(answer, "missing").Should().ContainSingle(
                item => item.GetProperty("appCode").GetString() == appCode &&
                        item.GetProperty("number").GetInt32() == number,
                $"the scan answer lists the missing port {appCode}:{number} once")
            .Subject;

    public static string StateOf(JsonElement item) => item.GetProperty("state").GetString()!;

    public static string TextOf(JsonElement item, string name) => item.GetProperty(name).GetString()!;

    public static string ConflictMessage(JsonElement item)
    {
        item.TryGetProperty("message", out var message)
            .Should().BeTrue("a conflict item carries a message");
        message.ValueKind.Should().Be(JsonValueKind.String);
        return message.GetString()!;
    }

    // ---------------- Seed ----------------

    public static async Task<Guid> SeedDatacenterAsync(AuditNodeWebApplicationFactory factory, string owner)
    {
        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Name = $"Scan lab {Guid.NewGuid():N}", Location = "Test"
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.Datacenters.Add(datacenter);
        await database.SaveChangesAsync();
        return datacenter.Id;
    }

    public static async Task<Guid> SeedServerAsync(
        AuditNodeWebApplicationFactory factory,
        string owner,
        Guid datacenterId,
        string hostname,
        string ipAddress)
    {
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, DatacenterId = datacenterId,
            Hostname = hostname, IpAddress = ipAddress, OsType = "Linux",
            Environment = "Production", Status = "Active"
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.Servers.Add(server);
        await database.SaveChangesAsync();
        return server.Id;
    }

    public static async Task<Guid> SeedApplicationAsync(
        AuditNodeWebApplicationFactory factory,
        string owner,
        string appCode,
        string appName,
        string ownerTeam = "Payments")
    {
        var application = new AppEntity
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, AppCode = appCode, AppName = appName,
            OwnerTeam = ownerTeam, Risk = "LOW", Icon = string.Empty, TechStack = "dotnet"
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.Applications.Add(application);
        await database.SaveChangesAsync();
        return application.Id;
    }

    public static async Task<Guid> SeedPortAsync(
        AuditNodeWebApplicationFactory factory,
        string owner,
        Guid serverId,
        Guid appId,
        int portNumber,
        string protocol = "TCP",
        bool probeEnabled = false,
        string probeKind = ProbeKinds.Tcp,
        string? httpPath = null)
    {
        var mapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, ServerId = serverId, AppId = appId,
            PortNumber = portNumber, Protocol = protocol, ProbeEnabled = probeEnabled,
            ProbeKind = probeKind, ProbeHttpPath = httpPath
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.PortMappings.Add(mapping);
        await database.SaveChangesAsync();
        return mapping.Id;
    }

    public static async Task<Guid> SeedDependencyAsync(
        AuditNodeWebApplicationFactory factory,
        string owner,
        Guid sourceAppId,
        Guid destAppId,
        Guid destPortId)
    {
        var dependency = new AppDependency
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, SourceAppId = sourceAppId,
            DestAppId = destAppId, DestPortId = destPortId,
            ConnectionType = "Automatic", CreatedAt = DateTime.UtcNow
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.AppDependencies.Add(dependency);
        await database.SaveChangesAsync();
        return dependency.Id;
    }

    public static async Task SetTopologyVersionAsync(
        AuditNodeWebApplicationFactory factory, string owner, long version)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var state = await database.OwnerCatalogStates
            .SingleOrDefaultAsync(item => item.OwnerUserId == owner);
        if (state is null)
        {
            database.OwnerCatalogStates.Add(new OwnerCatalogState
            {
                OwnerUserId = owner, TopologyVersion = version, UpdatedAt = DateTime.UtcNow
            });
        }
        else
        {
            state.TopologyVersion = version;
            state.UpdatedAt = DateTime.UtcNow;
        }
        await database.SaveChangesAsync();
    }

    public static async Task SetProbeEnabledAsync(
        AuditNodeWebApplicationFactory factory, Guid portMappingId, bool enabled)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var mapping = await database.PortMappings.SingleAsync(item => item.Id == portMappingId);
        mapping.ProbeEnabled = enabled;
        await database.SaveChangesAsync();
    }

    // ---------------- Readers ----------------

    public static async Task<CatalogSnapshot> ReadSnapshotAsync(
        AuditNodeWebApplicationFactory factory, string owner)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var state = await database.OwnerCatalogStates.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OwnerUserId == owner);
        return new CatalogSnapshot(
            await database.Datacenters.CountAsync(item => item.OwnerUserId == owner),
            await database.Servers.CountAsync(item => item.OwnerUserId == owner),
            await database.Applications.CountAsync(item => item.OwnerUserId == owner),
            await database.PortMappings.CountAsync(item => item.OwnerUserId == owner),
            await database.AppDependencies.CountAsync(item => item.OwnerUserId == owner),
            await database.Labels.CountAsync(item => item.OwnerUserId == owner),
            await database.ApplicationLabels.CountAsync(item => item.OwnerUserId == owner),
            await database.ServerLabels.CountAsync(item => item.OwnerUserId == owner),
            await database.OwnerCatalogStates.CountAsync(item => item.OwnerUserId == owner),
            state?.TopologyVersion ?? 0);
    }

    public static async Task<long> ReadTopologyVersionAsync(
        AuditNodeWebApplicationFactory factory, string owner)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var state = await database.OwnerCatalogStates.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OwnerUserId == owner);
        return state?.TopologyVersion ?? 0;
    }

    public static async Task<ServerRow[]> ReadServersAsync(
        AuditNodeWebApplicationFactory factory, string owner)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        return await database.Servers.AsNoTracking()
            .Where(item => item.OwnerUserId == owner)
            .Select(item => new ServerRow(
                item.Id, item.Hostname, item.IpAddress, item.Environment, item.DatacenterId))
            .ToArrayAsync();
    }

    public static async Task<ApplicationRow[]> ReadApplicationsAsync(
        AuditNodeWebApplicationFactory factory, string owner)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        return await database.Applications.AsNoTracking()
            .Where(item => item.OwnerUserId == owner)
            .Select(item => new ApplicationRow(item.Id, item.AppCode, item.AppName, item.OwnerTeam))
            .ToArrayAsync();
    }

    public static async Task<PortRow[]> ReadPortsAsync(
        AuditNodeWebApplicationFactory factory, string owner)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var ports = await database.PortMappings.AsNoTracking()
            .Where(item => item.OwnerUserId == owner)
            .ToArrayAsync();
        return ports
            .Select(item => new PortRow(
                item.Id, item.AppId, item.ServerId, item.PortNumber, item.Protocol,
                item.ProbeEnabled, item.ProbeKind, item.ProbeHttpPath))
            .ToArray();
    }

    public static async Task<PortRow> ReadPortAsync(
        AuditNodeWebApplicationFactory factory, Guid portMappingId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var mapping = await database.PortMappings.AsNoTracking()
            .SingleAsync(item => item.Id == portMappingId);
        return new PortRow(
            mapping.Id, mapping.AppId, mapping.ServerId, mapping.PortNumber, mapping.Protocol,
            mapping.ProbeEnabled, mapping.ProbeKind, mapping.ProbeHttpPath);
    }

    public static async Task<DependencyRow[]> ReadDependenciesAsync(
        AuditNodeWebApplicationFactory factory, string owner)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        return await database.AppDependencies.AsNoTracking()
            .Where(item => item.OwnerUserId == owner)
            .Select(item => new DependencyRow(
                item.Id, item.SourceAppId, item.DestAppId, item.DestPortId, item.ExternalServiceId))
            .ToArrayAsync();
    }

    public static async Task<ApplicationLabelRow[]> ReadApplicationLabelsAsync(
        AuditNodeWebApplicationFactory factory, Guid applicationId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        return await database.ApplicationLabels.AsNoTracking()
            .Where(link => link.ApplicationId == applicationId)
            .Join(
                database.Labels.AsNoTracking(),
                link => link.LabelId,
                label => label.Id,
                (link, label) => new ApplicationLabelRow(label.Id, label.Key, label.Value, label.Kind))
            .ToArrayAsync();
    }

    public static async Task<int> CountServerLabelsAsync(
        AuditNodeWebApplicationFactory factory, Guid serverId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        return await database.ServerLabels.AsNoTracking().CountAsync(link => link.ServerId == serverId);
    }
}

internal sealed record CatalogSnapshot(
    int Datacenters,
    int Servers,
    int Applications,
    int PortMappings,
    int AppDependencies,
    int Labels,
    int ApplicationLabels,
    int ServerLabels,
    int OwnerStates,
    long TopologyVersion);

internal sealed record ServerRow(
    Guid Id, string Hostname, string IpAddress, string Environment, Guid DatacenterId);

internal sealed record ApplicationRow(Guid Id, string AppCode, string AppName, string OwnerTeam);

internal sealed record PortRow(
    Guid Id,
    Guid AppId,
    Guid ServerId,
    int PortNumber,
    string Protocol,
    bool ProbeEnabled,
    string ProbeKind,
    string? ProbeHttpPath);

internal sealed record DependencyRow(
    Guid Id, Guid SourceAppId, Guid? DestAppId, Guid? DestPortId, Guid? ExternalServiceId);

internal sealed record ApplicationLabelRow(Guid LabelId, string Key, string Value, string Kind);
