using System.Net;
using System.Net.Sockets;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Runtime;

/// <summary>
/// A host that is not the probing instance still serves REST and the hub, but must not contact any
/// target: with two instances running, both would otherwise check every port mapping twice per
/// interval.
/// </summary>
[Trait("Category", "ApiIntegration")]
[Collection("RuntimeProbe")]
public sealed class RuntimeProbeDisabledTests(RuntimeProbeOffFactory factory)
    : IClassFixture<RuntimeProbeOffFactory>
{
    [Fact]
    public async Task A_host_with_the_prober_switched_off_contacts_no_target()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var mappingId = await SeedEnabledMappingAsync(port);

        // The factory's interval is one second, so this covers several rounds of a host that
        // would probe. The on-host in RuntimeProbeServiceTests stores a result in under a second.
        await Task.Delay(TimeSpan.FromSeconds(4));

        listener.Pending().Should().BeFalse(
            "RuntimeProbe:RunProber=false means this instance must not open a connection to any target");
        (await FindResultAsync(mappingId)).Should().BeNull(
            "a host that does not probe stores no result either");
    }

    private async Task<Guid> SeedEnabledMappingAsync(int port)
    {
        var owner = $"probe-off-{Guid.NewGuid():N}";
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Name = "Probe off lab", Location = "Test"
        };
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, DatacenterId = datacenter.Id, IpAddress = "127.0.0.1",
            Hostname = $"probe-off-{Guid.NewGuid():N}", OsType = "Linux", Environment = "Test", Status = "Active"
        };
        var application = new AuditNode.Domain.Entities.Application
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, AppCode = $"PRO{Guid.NewGuid():N}"[..10],
            AppName = "Probe off target", OwnerTeam = "core", Risk = "LOW", TechStack = "dotnet"
        };
        var mapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, ServerId = server.Id, AppId = application.Id,
            PortNumber = port, Protocol = "TCP", ProbeEnabled = true, ProbeKind = ProbeKinds.Tcp
        };

        database.AddRange(datacenter, server, application, mapping);
        await database.SaveChangesAsync();
        return mapping.Id;
    }

    private async Task<ProbeResult?> FindResultAsync(Guid portMappingId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        return await database.ProbeResults.AsNoTracking()
            .SingleOrDefaultAsync(result => result.PortMappingId == portMappingId);
    }
}
