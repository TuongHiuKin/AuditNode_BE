using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Application.DTOs;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests;

/// <summary>
/// Probe status is catalog data: a caller reads what the catalog already shows them and nothing
/// else, and only an owner or an editor can change what is probed.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ProbeStatusApiTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    [Fact]
    public async Task Status_list_returns_only_port_mappings_the_caller_can_read()
    {
        var owner = NewUser();
        var stranger = NewUser();
        var seeded = await SeedPortMappingAsync(owner, ProbeStatuses.Up, latencyMs: 12);

        using var ownerClient = await AuthorizedAsync(owner);
        using var strangerClient = await AuthorizedAsync(stranger);

        var visibleToOwner = await ownerClient.GetFromJsonAsync<List<ProbeStatusDto>>("/api/v1/probe-status");
        var visibleToStranger = await strangerClient.GetFromJsonAsync<List<ProbeStatusDto>>("/api/v1/probe-status");

        var row = visibleToOwner!.Single(item => item.PortMappingId == seeded.PortMappingId);
        row.Status.Should().Be(ProbeStatuses.Up);
        row.LatencyMs.Should().Be(12);
        row.CanEdit.Should().BeTrue("the caller owns the port mapping");

        visibleToStranger!.Should().NotContain(item => item.PortMappingId == seeded.PortMappingId);
    }

    [Fact]
    public async Task History_is_not_disclosed_for_a_port_mapping_the_caller_cannot_read()
    {
        var owner = NewUser();
        var stranger = NewUser();
        var seeded = await SeedPortMappingAsync(owner, ProbeStatuses.Down);
        await SeedStatusChangeAsync(seeded.PortMappingId, ProbeStatuses.Up, ProbeStatuses.Down);

        using var strangerClient = await AuthorizedAsync(stranger);
        var refused = await strangerClient.GetAsync($"/api/v1/probe-status/{seeded.PortMappingId}/history");

        refused.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var ownerClient = await AuthorizedAsync(owner);
        var history = await ownerClient.GetFromJsonAsync<List<ProbeStatusChangeDto>>(
            $"/api/v1/probe-status/{seeded.PortMappingId}/history");

        var change = history.Should().ContainSingle().Subject;
        change.OldStatus.Should().Be(ProbeStatuses.Up);
        change.NewStatus.Should().Be(ProbeStatuses.Down);
    }

    [Fact]
    public async Task Settings_change_is_refused_for_a_port_mapping_the_caller_cannot_read()
    {
        var owner = NewUser();
        var stranger = NewUser();
        var seeded = await SeedPortMappingAsync(owner, ProbeStatuses.Up);

        using var strangerClient = await AuthorizedAsync(stranger);
        var response = await strangerClient.PutAsJsonAsync(
            $"/api/v1/probe-status/{seeded.PortMappingId}/settings", EnableRequest());

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await PortMappingAsync(seeded.PortMappingId)).ProbeEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Viewer_grant_reads_the_status_but_cannot_change_the_settings()
    {
        var owner = NewUser();
        var viewer = NewUser();
        var seeded = await SeedPortMappingAsync(owner, ProbeStatuses.Up);
        await GrantBusinessLabelAsync(owner, viewer, seeded, LabelGrantPermissions.Viewer);

        using var viewerClient = await AuthorizedAsync(viewer);

        var rows = await viewerClient.GetFromJsonAsync<List<ProbeStatusDto>>("/api/v1/probe-status");
        var row = rows!.Single(item => item.PortMappingId == seeded.PortMappingId);
        row.CanEdit.Should().BeFalse("a viewer grant cannot change properties");

        var response = await viewerClient.PutAsJsonAsync(
            $"/api/v1/probe-status/{seeded.PortMappingId}/settings", EnableRequest());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PortMappingAsync(seeded.PortMappingId)).ProbeEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Owner_can_enable_http_probing_on_a_port_mapping()
    {
        var owner = NewUser();
        var seeded = await SeedPortMappingAsync(owner, ProbeStatuses.Unknown);

        using var client = await AuthorizedAsync(owner);
        var response = await client.PutAsJsonAsync(
            $"/api/v1/probe-status/{seeded.PortMappingId}/settings",
            new UpdateProbeSettingsDto { Enabled = true, Kind = ProbeKinds.Http, HttpPath = "/health" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<ProbeStatusDto>();
        body!.ProbeEnabled.Should().BeTrue();
        body.ProbeKind.Should().Be(ProbeKinds.Http);
        body.ProbeHttpPath.Should().Be("/health");

        var stored = await PortMappingAsync(seeded.PortMappingId);
        stored.ProbeEnabled.Should().BeTrue();
        stored.ProbeKind.Should().Be(ProbeKinds.Http);
        stored.ProbeHttpPath.Should().Be("/health");
    }

    [Fact]
    public async Task Invalid_probe_settings_are_rejected_without_storing_them()
    {
        var owner = NewUser();
        var seeded = await SeedPortMappingAsync(owner, ProbeStatuses.Unknown);

        using var client = await AuthorizedAsync(owner);
        var response = await client.PutAsJsonAsync(
            $"/api/v1/probe-status/{seeded.PortMappingId}/settings",
            new UpdateProbeSettingsDto { Enabled = true, Kind = "ICMP", HttpPath = "health" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PortMappingAsync(seeded.PortMappingId)).ProbeEnabled.Should().BeFalse();
    }

    private static UpdateProbeSettingsDto EnableRequest() =>
        new() { Enabled = true, Kind = ProbeKinds.Tcp, HttpPath = null };

    private static string NewUser() => $"probe-user-{Guid.NewGuid():N}";

    private async Task<HttpClient> AuthorizedAsync(string userId)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.CreateTokenAsync(userId));
        return client;
    }

    private async Task<SeededMapping> SeedPortMappingAsync(string ownerUserId, string status, int? latencyMs = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, Name = $"Lab {ownerUserId}", Location = "Test"
        };
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, DatacenterId = datacenter.Id,
            IpAddress = "127.0.0.1", Hostname = $"lab-{Guid.NewGuid():N}", OsType = "Linux",
            Environment = "Test", Status = "Active"
        };
        var application = new AuditNode.Domain.Entities.Application
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, AppCode = $"APP{Guid.NewGuid():N}"[..12],
            AppName = "Probe target", OwnerTeam = "core", Risk = "LOW", TechStack = "dotnet"
        };
        var mapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, ServerId = server.Id, AppId = application.Id,
            PortNumber = 8080, Protocol = "TCP", ProbeEnabled = false, ProbeKind = ProbeKinds.Tcp
        };

        database.AddRange(datacenter, server, application, mapping);

        if (status != ProbeStatuses.Unknown)
        {
            database.ProbeResults.Add(new ProbeResult
            {
                Id = Guid.NewGuid(), PortMappingId = mapping.Id, Status = status, LatencyMs = latencyMs,
                CheckedAt = DateTime.UtcNow, ChangedAt = DateTime.UtcNow
            });
        }

        await database.SaveChangesAsync();
        return new SeededMapping(mapping.Id, application.Id, server.Id);
    }

    private async Task SeedStatusChangeAsync(Guid portMappingId, string oldStatus, string newStatus)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.ProbeStatusChanges.Add(new ProbeStatusChange
        {
            Id = Guid.NewGuid(), PortMappingId = portMappingId, OldStatus = oldStatus,
            NewStatus = newStatus, At = DateTime.UtcNow.AddMinutes(-5)
        });
        await database.SaveChangesAsync();
    }

    private async Task GrantBusinessLabelAsync(
        string ownerUserId, string granteeUserId, SeededMapping seeded, string permission)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var label = new Label
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerUserId, Key = "team", Value = $"team-{Guid.NewGuid():N}",
            Kind = LabelKinds.Business
        };
        database.AddRange(
            label,
            new ApplicationLabel
            {
                OwnerUserId = ownerUserId, ApplicationId = seeded.ApplicationId, LabelId = label.Id
            },
            new ServerLabel
            {
                OwnerUserId = ownerUserId, ServerId = seeded.ServerId, LabelId = label.Id
            },
            new LabelGrant
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerUserId, LabelId = label.Id, GranteeUserId = granteeUserId,
                Permission = permission, CreatedByUserId = ownerUserId
            });
        await database.SaveChangesAsync();
    }

    private async Task<PortMapping> PortMappingAsync(Guid portMappingId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        return await database.PortMappings.AsNoTracking().SingleAsync(mapping => mapping.Id == portMappingId);
    }

    private sealed record SeededMapping(Guid PortMappingId, Guid ApplicationId, Guid ServerId);
}
