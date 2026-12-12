using System.Diagnostics;
using System.Net;
using AuditNode.Domain.Constants;
using AuditNode.Infrastructure.Runtime;
using FluentAssertions;
using Xunit;

namespace AuditNode.Tests.Runtime;

/// <summary>
/// The prober decides what "up" means for a port, so each case is measured against a socket on
/// this machine: a listening port, a port nothing listens on, and a socket that never answers.
/// </summary>
public sealed class PortProberTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Listening_tcp_port_is_up()
    {
        await using var listener = LocalListener.Closing();

        var outcome = await Prober().ProbeAsync(
            new ProbeTarget("127.0.0.1", listener.Port, ProbeKinds.Tcp, null), Timeout);

        outcome.Status.Should().Be(ProbeStatuses.Up);
        outcome.LatencyMs.Should().NotBeNull();
        outcome.LatencyMs.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task Closed_tcp_port_is_down()
    {
        var port = LocalListener.ClosedPort();

        var outcome = await Prober().ProbeAsync(
            new ProbeTarget("127.0.0.1", port, ProbeKinds.Tcp, null), Timeout);

        outcome.Status.Should().Be(ProbeStatuses.Down);
        outcome.LatencyMs.Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, ProbeStatuses.Up)]
    [InlineData(HttpStatusCode.NoContent, ProbeStatuses.Up)]
    [InlineData(HttpStatusCode.NotFound, ProbeStatuses.Up)]
    [InlineData(HttpStatusCode.InternalServerError, ProbeStatuses.Down)]
    public async Task Http_probe_reads_the_status_code(HttpStatusCode answer, string expected)
    {
        await using var listener = LocalListener.Answering(answer);

        var outcome = await Prober().ProbeAsync(
            new ProbeTarget("127.0.0.1", listener.Port, ProbeKinds.Http, "/health"), Timeout);

        outcome.Status.Should().Be(expected);
    }

    [Fact]
    public async Task Http_probe_that_never_answers_is_down_after_the_timeout()
    {
        await using var listener = LocalListener.Silent();
        var timeout = TimeSpan.FromMilliseconds(300);

        var started = Stopwatch.StartNew();
        var outcome = await Prober().ProbeAsync(
            new ProbeTarget("127.0.0.1", listener.Port, ProbeKinds.Http, "/"), timeout);
        started.Stop();

        outcome.Status.Should().Be(ProbeStatuses.Down);
        outcome.LatencyMs.Should().BeNull();
        started.Elapsed.Should().BeGreaterThanOrEqualTo(timeout);
    }

    private static PortProber Prober() =>
        new(new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }));
}
