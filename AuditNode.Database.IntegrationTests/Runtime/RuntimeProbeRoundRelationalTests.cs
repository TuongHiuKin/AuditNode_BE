using System.Net;
using System.Net.Sockets;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Runtime;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using AppEntity = AuditNode.Domain.Entities.Application;

namespace AuditNode.Database.IntegrationTests.Runtime;

/// <summary>
/// A probe round on PostgreSQL removes status changes outside the retention window with a
/// set-based delete, the branch the in-memory unit tests never reach. Newer changes and the
/// latest result of every port mapping stay.
/// </summary>
[Trait("Category", "PostgreSQL")]
[Trait("Suite", "Relational")]
[Collection(PostgreSqlCollection.Name)]
public sealed class RuntimeProbeRoundRelationalTests(PostgreSqlDatabaseFixture database)
{
    [Fact]
    public async Task A_round_prunes_old_history_and_keeps_newer_changes_and_latest_results()
    {
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var seed = await SeedAsync(database.ConnectionString, now);
        var options = new RuntimeProbeOptions
        {
            AllowedRanges = ["127.0.0.1"],
            TimeoutSeconds = 5,
            HistoryHours = 24,
            MaxParallel = 2
        };
        using var httpClient = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });

        await using (var context = PostgreSqlTestEnvironment.CreateContext(database.ConnectionString))
        {
            var round = new RuntimeProbeRound(
                context,
                new PortProber(httpClient),
                new ProbeAddressAllowList(options),
                Options.Create(options),
                new FixedClock(now),
                new NoPublisher());

            (await round.RunOnceAsync()).Should().Be(1);
        }

        await using var verification = PostgreSqlTestEnvironment.CreateContext(database.ConnectionString);
        var changes = await verification.ProbeStatusChanges.AsNoTracking()
            .Where(change => change.PortMappingId == seed.ActiveMappingId)
            .ToListAsync();
        changes.Should().ContainSingle("the round drops the transition older than the retention window");
        changes[0].Id.Should().Be(seed.RecentChangeId);

        var results = await verification.ProbeResults.AsNoTracking()
            .Where(result => result.PortMappingId == seed.ActiveMappingId || result.PortMappingId == seed.IdleMappingId)
            .ToListAsync();
        results.Should().HaveCount(2, "pruning the history leaves every latest result row in place");
        var activeResult = results.Single(result => result.PortMappingId == seed.ActiveMappingId);
        activeResult.Status.Should().Be(ProbeStatuses.Down);
        activeResult.CheckedAt.Should().Be(now.UtcDateTime);
        activeResult.ChangedAt.Should().Be(seed.RecentChangeAt);
        var idleResult = results.Single(result => result.PortMappingId == seed.IdleMappingId);
        idleResult.Status.Should().Be(ProbeStatuses.Up);
        idleResult.CheckedAt.Should().Be(seed.IdleCheckedAt);
    }

    private static async Task<Seed> SeedAsync(string connectionString, DateTimeOffset now)
    {
        var owner = $"probe-round-owner-{Guid.NewGuid():N}";
        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Name = "Probe round", Location = "Test"
        };
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, DatacenterId = datacenter.Id,
            Hostname = "probe-round", IpAddress = "127.0.0.1", OsType = "Linux",
            Environment = "Test", Status = "Up"
        };
        var application = new AppEntity
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, AppCode = $"PROBE-{Guid.NewGuid():N}"[..24],
            AppName = "Probe round app", OwnerTeam = "Test", Risk = "Low", Icon = string.Empty,
            TechStack = string.Empty
        };
        var activeMapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, ServerId = server.Id, AppId = application.Id,
            PortNumber = ClosedPort(), Protocol = "TCP", ProbeEnabled = true, ProbeKind = ProbeKinds.Tcp
        };
        var idleMapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, ServerId = server.Id, AppId = application.Id,
            PortNumber = 65399, Protocol = "TCP", ProbeEnabled = false, ProbeKind = ProbeKinds.Tcp
        };
        var recentChangeAt = now.AddHours(-1).UtcDateTime;
        var idleCheckedAt = now.AddHours(-48).UtcDateTime;
        var oldChange = new ProbeStatusChange
        {
            Id = Guid.NewGuid(), PortMappingId = activeMapping.Id,
            OldStatus = ProbeStatuses.Unknown, NewStatus = ProbeStatuses.Up,
            At = now.AddHours(-25).UtcDateTime
        };
        var recentChange = new ProbeStatusChange
        {
            Id = Guid.NewGuid(), PortMappingId = activeMapping.Id,
            OldStatus = ProbeStatuses.Up, NewStatus = ProbeStatuses.Down,
            At = recentChangeAt
        };
        var activeResult = new ProbeResult
        {
            Id = Guid.NewGuid(), PortMappingId = activeMapping.Id, Status = ProbeStatuses.Down,
            LatencyMs = null, CheckedAt = now.AddHours(-2).UtcDateTime, ChangedAt = recentChangeAt
        };
        var idleResult = new ProbeResult
        {
            Id = Guid.NewGuid(), PortMappingId = idleMapping.Id, Status = ProbeStatuses.Up,
            LatencyMs = 12, CheckedAt = idleCheckedAt, ChangedAt = idleCheckedAt
        };

        await using var context = PostgreSqlTestEnvironment.CreateContext(connectionString);
        context.AddRange(
            datacenter, server, application, activeMapping, idleMapping,
            oldChange, recentChange, activeResult, idleResult);
        await context.SaveChangesAsync();
        return new Seed(activeMapping.Id, idleMapping.Id, recentChange.Id, recentChangeAt, idleCheckedAt);
    }

    private static int ClosedPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private sealed record Seed(
        Guid ActiveMappingId,
        Guid IdleMappingId,
        Guid RecentChangeId,
        DateTime RecentChangeAt,
        DateTime IdleCheckedAt);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class NoPublisher : IProbeStatusChangePublisher
    {
        public Task PublishAsync(ProbeStatusChangeNotice notice, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
