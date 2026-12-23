using System.Net.Http.Headers;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AppEntity = AuditNode.Domain.Entities.Application;

namespace AuditNode.API.IntegrationTests.Applications;

/// <summary>
/// One owner catalog for the deployment-move tests: two source servers, one target server, three
/// applications to move and a fourth "Holder" application that already listens on the target.
/// Every test seeds its own owner, so a shared database cannot leak between tests.
/// </summary>
internal static class MoveApplicationsTestData
{
    public const int HolderPort = 8080;
    public const int PortOne = 8081;
    public const int PortTwo = 8082;
    public const int PortThree = 8083;

    public const string OneName = "Alpha";
    public const string TwoName = "Beta";
    public const string ThreeName = "Gamma";
    public const string HolderName = "Holder";

    public const string SourceOneHostname = "app-one";
    public const string SourceTwoHostname = "app-two";
    public const string TargetHostname = "target-one";

    public static string NewUser(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    public static async Task<MoveCatalog> SeedCatalogAsync(
        AuditNodeWebApplicationFactory factory,
        string? owner = null)
    {
        owner ??= NewUser("move-owner");
        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Name = $"Move lab {owner}", Location = "Test"
        };
        var sourceOne = Server(owner, datacenter.Id, SourceOneHostname, "10.150.1.1");
        var sourceTwo = Server(owner, datacenter.Id, SourceTwoHostname, "10.150.1.2");
        var target = Server(owner, datacenter.Id, TargetHostname, "10.150.1.3");
        var appOne = App(owner, "MOVE-ALPHA", OneName);
        var appTwo = App(owner, "MOVE-BETA", TwoName);
        var appThree = App(owner, "MOVE-GAMMA", ThreeName);
        var holderApp = App(owner, "MOVE-HOLDER", HolderName);
        var mappingOne = Mapping(owner, sourceOne.Id, appOne.Id, PortOne);
        var mappingTwo = Mapping(owner, sourceTwo.Id, appTwo.Id, PortTwo);
        var mappingThree = Mapping(owner, sourceTwo.Id, appThree.Id, PortThree);
        var holderMapping = Mapping(owner, target.Id, holderApp.Id, HolderPort);

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.AddRange(
            datacenter, sourceOne, sourceTwo, target,
            appOne, appTwo, appThree, holderApp,
            mappingOne, mappingTwo, mappingThree, holderMapping);
        await database.SaveChangesAsync();

        return new MoveCatalog(
            owner,
            sourceOne.Id, sourceTwo.Id, target.Id,
            appOne.Id, appTwo.Id, appThree.Id, holderApp.Id,
            mappingOne.Id, mappingTwo.Id, mappingThree.Id, holderMapping.Id);
    }

    public static async Task<HttpClient> ClientAsync(AuditNodeWebApplicationFactory factory, string userId)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.CreateTokenAsync(userId));
        return client;
    }

    public static async Task<MappingRow> ReadMappingAsync(
        AuditNodeWebApplicationFactory factory, Guid portMappingId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var mapping = await database.PortMappings.AsNoTracking()
            .SingleAsync(item => item.Id == portMappingId);
        return new MappingRow(mapping.Id, mapping.AppId, mapping.ServerId, mapping.PortNumber);
    }

    public static async Task<IReadOnlyList<MappingRow>> ReadMappingsOnPortAsync(
        AuditNodeWebApplicationFactory factory, string owner, Guid serverId, int portNumber)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        return await database.PortMappings.AsNoTracking()
            .Where(item => item.OwnerUserId == owner && item.ServerId == serverId && item.PortNumber == portNumber)
            .Select(item => new MappingRow(item.Id, item.AppId, item.ServerId, item.PortNumber))
            .ToListAsync();
    }

    public static async Task<long> ReadVersionAsync(AuditNodeWebApplicationFactory factory, string owner)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var state = await database.OwnerCatalogStates.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OwnerUserId == owner);
        return state?.TopologyVersion ?? 0;
    }

    /// <summary>appOne depends on appTwo through appTwo's port mapping.</summary>
    public static async Task<Guid> SeedDependencyAsync(
        AuditNodeWebApplicationFactory factory, MoveCatalog catalog)
    {
        var dependency = new AppDependency
        {
            Id = Guid.NewGuid(),
            OwnerUserId = catalog.Owner,
            SourceAppId = catalog.AppOneId,
            DestAppId = catalog.AppTwoId,
            DestPortId = catalog.MappingTwoId,
            ConnectionType = "Automatic",
            CreatedAt = DateTime.UtcNow
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.AppDependencies.Add(dependency);
        await database.SaveChangesAsync();
        return dependency.Id;
    }

    public static async Task<DependencyRow> ReadDependencyAsync(
        AuditNodeWebApplicationFactory factory, Guid dependencyId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var dependency = await database.AppDependencies.AsNoTracking()
            .SingleAsync(item => item.Id == dependencyId);
        return new DependencyRow(
            dependency.Id, dependency.SourceAppId, dependency.DestAppId, dependency.DestPortId);
    }

    public static async Task<Guid> SeedServerAsync(
        AuditNodeWebApplicationFactory factory, string owner, string hostname)
    {
        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Name = $"Lab {owner}", Location = "Test"
        };
        var server = Server(owner, datacenter.Id, hostname, "10.150.2.10");
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.AddRange(datacenter, server);
        await database.SaveChangesAsync();
        return server.Id;
    }

    /// <summary>
    /// One business label carrying the named resources and one grant for the grantee, which is what
    /// <c>LabelAccessService</c> reads to decide readability and edit rights.
    /// </summary>
    public static async Task GrantBusinessLabelAsync(
        AuditNodeWebApplicationFactory factory,
        string owner,
        string grantee,
        string permission,
        IReadOnlyCollection<Guid> applicationIds,
        IReadOnlyCollection<Guid> serverIds)
    {
        var label = new Label
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Key = "team",
            Value = $"team-{Guid.NewGuid():N}", Kind = LabelKinds.Business
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.Add(label);
        database.AddRange(applicationIds.Select(applicationId => new ApplicationLabel
        {
            OwnerUserId = owner, ApplicationId = applicationId, LabelId = label.Id
        }));
        database.AddRange(serverIds.Select(serverId => new ServerLabel
        {
            OwnerUserId = owner, ServerId = serverId, LabelId = label.Id
        }));
        database.LabelGrants.Add(new LabelGrant
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, LabelId = label.Id, GranteeUserId = grantee,
            Permission = permission, CreatedByUserId = owner
        });
        await database.SaveChangesAsync();
    }

    public static object Item(Guid portMappingId, int? portNumber = null) =>
        portNumber.HasValue
            ? new { portMappingId, portNumber = portNumber.Value }
            : new { portMappingId };

    public static object Body(Guid targetServerId, params object[] items) => new { targetServerId, items };

    public static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        text.Should().NotBeNullOrWhiteSpace("a response body was expected");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    public static JsonElement ItemOf(JsonElement body, Guid portMappingId)
    {
        body.TryGetProperty("items", out var items).Should().BeTrue("the response answers with an items list");
        var matches = items.EnumerateArray()
            .Where(item => item.TryGetProperty("portMappingId", out var id) && id.GetGuid() == portMappingId)
            .ToList();
        matches.Should().ContainSingle($"the response lists the item for deployment {portMappingId}");
        return matches[0];
    }

    public static string? ConflictOf(JsonElement item) =>
        item.TryGetProperty("conflict", out var conflict) && conflict.ValueKind == JsonValueKind.String
            ? conflict.GetString()
            : null;

    public static string? ConflictApplicationNameOf(JsonElement item) =>
        item.TryGetProperty("conflictApplicationName", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;

    private static Server Server(string owner, Guid datacenterId, string hostname, string ipAddress) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, DatacenterId = datacenterId,
        Hostname = hostname, IpAddress = ipAddress, OsType = "Linux", Environment = "Production", Status = "Active"
    };

    private static AppEntity App(string owner, string code, string name) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, AppCode = code, AppName = name,
        OwnerTeam = "core", Risk = "LOW", Icon = string.Empty, TechStack = "dotnet"
    };

    private static PortMapping Mapping(string owner, Guid serverId, Guid appId, int portNumber) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, ServerId = serverId, AppId = appId,
        PortNumber = portNumber, Protocol = "TCP", ProbeEnabled = false, ProbeKind = ProbeKinds.Tcp
    };
}

internal sealed record MoveCatalog(
    string Owner,
    Guid SourceOneId,
    Guid SourceTwoId,
    Guid TargetId,
    Guid AppOneId,
    Guid AppTwoId,
    Guid AppThreeId,
    Guid HolderAppId,
    Guid MappingOneId,
    Guid MappingTwoId,
    Guid MappingThreeId,
    Guid HolderMappingId);

internal sealed record MappingRow(Guid Id, Guid AppId, Guid ServerId, int PortNumber);

internal sealed record DependencyRow(Guid Id, Guid SourceAppId, Guid? DestAppId, Guid? DestPortId);
