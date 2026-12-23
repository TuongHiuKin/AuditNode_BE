using System.Net;
using System.Net.Sockets;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Runtime;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Runtime;

/// <summary>
/// The prober only does anything when the host can build it and its timer fires. Both are checked
/// here, against a listener on this machine.
/// </summary>
[Trait("Category", "ApiIntegration")]
[Collection("RuntimeProbe")]
public sealed class RuntimeProbeServiceTests(RuntimeProbeFactory factory)
    : IClassFixture<RuntimeProbeFactory>
{
    /// <summary>
    /// Longer than the host's probe limit, so a round that is slow on a busy runner still gets
    /// to store its result before the test gives up on it.
    /// </summary>
    private static readonly TimeSpan ResultWait = TimeSpan.FromSeconds(60);

    [Fact]
    public void Round_can_be_resolved_from_the_api_container()
    {
        using var scope = factory.Services.CreateScope();

        var round = scope.ServiceProvider.GetService<RuntimeProbeRound>();

        round.Should().NotBeNull("the hosted service asks the container for this type on every tick");
    }

    [Fact]
    public async Task Hosted_service_stores_a_status_for_an_enabled_port()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var mappingId = await SeedEnabledMappingAsync(port);

        var stored = await WaitForStatusAsync(mappingId, ResultWait);

        stored.Should().NotBeNull("the hosted service probes enabled port mappings on its interval");
        stored!.Status.Should().Be(ProbeStatuses.Up);
    }

    private async Task<Guid> SeedEnabledMappingAsync(int port)
    {
        var owner = $"probe-service-{Guid.NewGuid():N}";
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Name = "Probe lab", Location = "Test"
        };
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, DatacenterId = datacenter.Id, IpAddress = "127.0.0.1",
            Hostname = $"probe-lab-{Guid.NewGuid():N}", OsType = "Linux", Environment = "Test", Status = "Active"
        };
        var application = new AuditNode.Domain.Entities.Application
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, AppCode = $"PRB{Guid.NewGuid():N}"[..10],
            AppName = "Probe target", OwnerTeam = "core", Risk = "LOW", TechStack = "dotnet"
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

    private async Task<ProbeResult?> WaitForStatusAsync(Guid portMappingId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            var stored = await database.ProbeResults.AsNoTracking()
                .SingleOrDefaultAsync(result => result.PortMappingId == portMappingId);
            if (stored is not null) return stored;

            await Task.Delay(250);
        }

        return null;
    }
}

/// <summary>A host that may probe loopback, with a short interval so a test need not wait long.</summary>
public sealed class RuntimeProbeFactory() : AuditNodeWebApplicationFactory(TestDatabase.RequireConnectionString())
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        // Read while Program builds the pipeline, before ConfigureAppConfiguration sources merge.
        builder.UseSetting("RuntimeProbe:AllowedRanges:0", "127.0.0.1/32");
        builder.UseSetting("RuntimeProbe:IntervalSeconds", "1");
        builder.UseSetting("RuntimeProbe:TimeoutSeconds", "30");
    }
}

/// <summary>
/// The two hosts below share one database and one loopback target, so they must not run at
/// the same time: a probing host would store the row the switched-off host asserts is absent.
/// </summary>
[CollectionDefinition("RuntimeProbe", DisableParallelization = true)]
public sealed class RuntimeProbeCollection;

/// <summary>The same host with RuntimeProbe:RunProber turned off, as a second instance would be.</summary>
public sealed class RuntimeProbeOffFactory() : AuditNodeWebApplicationFactory(TestDatabase.RequireConnectionString())
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.UseSetting("RuntimeProbe:AllowedRanges:0", "127.0.0.1/32");
        builder.UseSetting("RuntimeProbe:IntervalSeconds", "1");
        builder.UseSetting("RuntimeProbe:TimeoutSeconds", "30");
        builder.UseSetting("RuntimeProbe:RunProber", "false");
    }
}
