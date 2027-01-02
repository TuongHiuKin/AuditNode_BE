using Microsoft.Extensions.Options;
using System.Net;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Infrastructure.Runtime;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AuditNode.Tests.Runtime;

/// <summary>
/// One pass over the enabled port mappings: which targets are contacted, what is stored, and
/// what is dropped. The listeners are local, so the allowed-range boundary is measured rather
/// than assumed.
/// </summary>
public sealed class RuntimeProbeRoundTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-12T07:00:00Z");

    /// <summary>
    /// How long a round waits for a probe, and a test waits for the listener's accept loop to
    /// record a connection. No test in this class measures the timeout: a busy runner has to be
    /// able to be slow without turning a listening port into <see cref="ProbeStatuses.Down"/>.
    /// </summary>
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Enabled_port_inside_the_allowed_ranges_is_probed_and_stored()
    {
        await using var context = NewContext();
        await using var listener = LocalListener.Closing();
        var mappingId = await SeedAsync(context, "127.0.0.1", listener.Port, enabled: true);
        var clock = new TestClock(Start);

        var probed = await Round(context, clock, Allowed("127.0.0.1")).RunOnceAsync();

        probed.Should().Be(1);
        (await listener.WaitForAcceptedAsync(1, ProbeLimit)).Should().BeTrue(
            "the probe reached the listening port, and the accept loop records it on its own thread");
        listener.Accepted.Should().Be(1);
        var result = await context.ProbeResults.SingleAsync();
        result.PortMappingId.Should().Be(mappingId);
        result.Status.Should().Be(ProbeStatuses.Up);
        result.LatencyMs.Should().NotBeNull();
        result.CheckedAt.Should().Be(clock.GetUtcNow().UtcDateTime);
        result.ChangedAt.Should().Be(result.CheckedAt);
        var change = await context.ProbeStatusChanges.SingleAsync();
        change.OldStatus.Should().Be(ProbeStatuses.Unknown);
        change.NewStatus.Should().Be(ProbeStatuses.Up);
        change.At.Should().Be(clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task Target_outside_the_allowed_ranges_is_never_contacted()
    {
        await using var context = NewContext();
        await using var listener = LocalListener.Closing();
        await SeedAsync(context, "127.0.0.1", listener.Port, enabled: true);
        var clock = new TestClock(Start);

        var probed = await Round(context, clock, Allowed("10.1.0.0/24")).RunOnceAsync();

        probed.Should().Be(0);
        listener.Accepted.Should().Be(0, "the target is outside the configured ranges");
        (await context.ProbeResults.CountAsync()).Should().Be(0);
        (await context.ProbeStatusChanges.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Port_mapping_with_probing_off_is_not_contacted()
    {
        await using var context = NewContext();
        await using var listener = LocalListener.Closing();
        await SeedAsync(context, "127.0.0.1", listener.Port, enabled: false);
        var clock = new TestClock(Start);

        var probed = await Round(context, clock, Allowed("127.0.0.1")).RunOnceAsync();

        probed.Should().Be(0);
        listener.Accepted.Should().Be(0);
        (await context.ProbeResults.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Empty_allowed_ranges_disable_probing()
    {
        await using var context = NewContext();
        await using var listener = LocalListener.Closing();
        await SeedAsync(context, "127.0.0.1", listener.Port, enabled: true);
        var clock = new TestClock(Start);

        var probed = await Round(context, clock, Allowed()).RunOnceAsync();

        probed.Should().Be(0);
        listener.Accepted.Should().Be(0);
    }

    [Fact]
    public async Task Second_round_with_the_same_status_adds_no_change_but_moves_checked_at()
    {
        await using var context = NewContext();
        await using var listener = LocalListener.Closing();
        await SeedAsync(context, "127.0.0.1", listener.Port, enabled: true);
        var clock = new TestClock(Start);
        var round = Round(context, clock, Allowed("127.0.0.1"));

        await round.RunOnceAsync();
        clock.Now = Start.AddSeconds(30);
        await round.RunOnceAsync();

        (await context.ProbeStatusChanges.CountAsync()).Should().Be(1);
        var result = await context.ProbeResults.SingleAsync();
        result.Status.Should().Be(ProbeStatuses.Up);
        result.CheckedAt.Should().Be(clock.GetUtcNow().UtcDateTime);
        result.ChangedAt.Should().Be(Start.UtcDateTime);
    }

    [Fact]
    public async Task Status_change_is_recorded_when_the_port_goes_down()
    {
        await using var context = NewContext();
        await using var listener = LocalListener.Closing();
        var mappingId = await SeedAsync(context, "127.0.0.1", listener.Port, enabled: true);
        var clock = new TestClock(Start);
        var round = Round(context, clock, Allowed("127.0.0.1"));

        await round.RunOnceAsync();
        clock.Now = Start.AddSeconds(30);
        await listener.DisposeAsync();

        // The mapping keeps the port number of the listener that is now closed.
        await round.RunOnceAsync();

        var changes = await context.ProbeStatusChanges.OrderBy(change => change.At).ToListAsync();
        changes.Should().HaveCount(2);
        changes[1].PortMappingId.Should().Be(mappingId);
        changes[1].OldStatus.Should().Be(ProbeStatuses.Up);
        changes[1].NewStatus.Should().Be(ProbeStatuses.Down);
        (await context.ProbeResults.SingleAsync()).Status.Should().Be(ProbeStatuses.Down);
    }

    [Fact]
    public async Task Status_change_moves_changed_at_to_the_round_that_saw_it()
    {
        await using var context = NewContext();
        await using var listener = LocalListener.Closing();
        await SeedAsync(context, "127.0.0.1", listener.Port, enabled: true);
        var clock = new TestClock(Start);
        var round = Round(context, clock, Allowed("127.0.0.1"));

        await round.RunOnceAsync();
        clock.Now = Start.AddSeconds(30);
        await listener.DisposeAsync();
        await round.RunOnceAsync();

        var afterChange = await context.ProbeResults.SingleAsync();
        afterChange.Status.Should().Be(ProbeStatuses.Down);
        afterChange.CheckedAt.Should().Be(Start.AddSeconds(30).UtcDateTime);
        afterChange.ChangedAt.Should().Be(Start.AddSeconds(30).UtcDateTime);

        clock.Now = Start.AddSeconds(90);
        await round.RunOnceAsync();

        var afterSameStatus = await context.ProbeResults.SingleAsync();
        afterSameStatus.CheckedAt.Should().Be(Start.AddSeconds(90).UtcDateTime);
        afterSameStatus.ChangedAt.Should().Be(Start.AddSeconds(30).UtcDateTime);
    }

    [Fact]
    public async Task History_older_than_the_window_is_pruned()
    {
        await using var context = NewContext();
        await using var listener = LocalListener.Closing();
        var mappingId = await SeedAsync(context, "127.0.0.1", listener.Port, enabled: true);
        var clock = new TestClock(Start);
        context.ProbeResults.Add(new ProbeResult
        {
            Id = Guid.NewGuid(),
            PortMappingId = mappingId,
            Status = ProbeStatuses.Up,
            LatencyMs = 4,
            CheckedAt = Start.UtcDateTime.AddHours(-1),
            ChangedAt = Start.UtcDateTime.AddHours(-1)
        });
        context.ProbeStatusChanges.AddRange(
            new ProbeStatusChange
            {
                Id = Guid.NewGuid(), PortMappingId = mappingId,
                OldStatus = ProbeStatuses.Unknown, NewStatus = ProbeStatuses.Up,
                At = Start.UtcDateTime.AddHours(-25)
            },
            new ProbeStatusChange
            {
                Id = Guid.NewGuid(), PortMappingId = mappingId,
                OldStatus = ProbeStatuses.Up, NewStatus = ProbeStatuses.Down,
                At = Start.UtcDateTime.AddHours(-1)
            });
        await context.SaveChangesAsync();

        await Round(context, clock, Allowed("127.0.0.1")).RunOnceAsync();

        var remaining = await context.ProbeStatusChanges.ToListAsync();
        remaining.Should().ContainSingle();
        remaining[0].At.Should().Be(Start.UtcDateTime.AddHours(-1));
    }

    [Fact]
    public async Task One_round_probes_at_most_max_parallel_targets_at_a_time()
    {
        await using var context = NewContext();
        await using var listener = LocalListener.DelayedAnswer(TimeSpan.FromMilliseconds(200), HttpStatusCode.OK);
        for (var index = 0; index < 6; index++)
            await SeedAsync(context, "127.0.0.1", listener.Port, enabled: true, kind: ProbeKinds.Http, path: "/health");

        var options = Allowed("127.0.0.1");
        options.MaxParallel = 2;

        var probed = await Round(context, new TestClock(Start), options).RunOnceAsync();

        probed.Should().Be(6);
        listener.MaxConcurrent.Should().Be(2);
    }

    [Fact]
    public async Task A_transition_is_published_once_and_an_unchanged_round_publishes_nothing()
    {
        await using var context = NewContext();
        await using var listener = LocalListener.Closing();
        var mappingId = await SeedAsync(context, "127.0.0.1", listener.Port, enabled: true);
        var clock = new TestClock(Start);
        var published = new RecordingPublisher();
        var round = Round(context, clock, Allowed("127.0.0.1"), published);

        await round.RunOnceAsync();

        var first = published.Notices.Should().ContainSingle().Subject;
        first.PortMappingId.Should().Be(mappingId);
        first.OldStatus.Should().Be(ProbeStatuses.Unknown);
        first.NewStatus.Should().Be(ProbeStatuses.Up);
        first.CheckedAt.Should().Be(clock.GetUtcNow().UtcDateTime);

        clock.Now = Start.AddSeconds(30);
        await round.RunOnceAsync();

        published.Notices.Should().ContainSingle("a round that finds the same status records no transition");

        await listener.DisposeAsync();
        await round.RunOnceAsync();

        published.Notices.Should().HaveCount(2);
        published.Notices[1].OldStatus.Should().Be(ProbeStatuses.Up);
        published.Notices[1].NewStatus.Should().Be(ProbeStatuses.Down);
    }

    private static RuntimeProbeOptions Allowed(params string[] ranges) =>
        new() { AllowedRanges = ranges, TimeoutSeconds = (int)ProbeLimit.TotalSeconds, HistoryHours = 24, MaxParallel = 4 };

    private static RuntimeProbeRound Round(
        AuditDbContext context, TestClock clock, RuntimeProbeOptions options, RecordingPublisher? publisher = null) =>
        new(
            context,
            new PortProber(new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })),
            new ProbeAddressAllowList(options),
            Options.Create(options),
            clock,
            publisher ?? new RecordingPublisher());

    /// <summary>Keeps what a round would have pushed, so publishing is measured without a hub.</summary>
    private sealed class RecordingPublisher : IProbeStatusChangePublisher
    {
        public List<ProbeStatusChangeNotice> Notices { get; } = [];

        public Task PublishAsync(
            ProbeStatusChangeNotice notice, CancellationToken cancellationToken = default)
        {
            Notices.Add(notice);
            return Task.CompletedTask;
        }
    }

    private static AuditDbContext NewContext() =>
        new(new DbContextOptionsBuilder<AuditDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static async Task<Guid> SeedAsync(
        AuditDbContext context, string ipAddress, int port, bool enabled, string kind = ProbeKinds.Tcp, string? path = null)
    {
        var datacenter = new Datacenter { Id = Guid.NewGuid(), OwnerUserId = "owner", Name = "lab", Location = "lab" };
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", DatacenterId = datacenter.Id, IpAddress = ipAddress,
            Hostname = "local", OsType = "Linux", Environment = "Lab", Status = "Active"
        };
        var application = new AuditNode.Domain.Entities.Application
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", AppCode = "LOCAL", AppName = "Local", OwnerTeam = "core",
            Risk = "LOW", TechStack = "dotnet"
        };
        var mapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", ServerId = server.Id, AppId = application.Id, PortNumber = port,
            Protocol = "TCP", ProbeEnabled = enabled, ProbeKind = kind, ProbeHttpPath = path
        };
        context.AddRange(datacenter, server, application, mapping);
        await context.SaveChangesAsync();
        return mapping.Id;
    }
}

/// <summary>A clock the test moves by hand, so "checked 30 s later" needs no waiting.</summary>
internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}
