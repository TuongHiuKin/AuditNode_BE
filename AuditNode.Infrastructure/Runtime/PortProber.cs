using System.Diagnostics;
using System.Net.Sockets;
using AuditNode.Domain.Constants;

namespace AuditNode.Infrastructure.Runtime;

/// <summary>
/// Turns one <see cref="ProbeTarget"/> into an outcome: a TCP connection for
/// <see cref="ProbeKinds.Tcp"/>, a GET for <see cref="ProbeKinds.Http"/>. Each check is bounded by
/// the caller's timeout, and a target that does not answer is reported as
/// <see cref="ProbeStatuses.Down"/> rather than as an error.
/// </summary>
public sealed class PortProber(HttpClient httpClient)
{
    /// <summary>Status codes below this come from an application that answered as designed.</summary>
    private const int ServerError = 500;

    public async Task<ProbeOutcome> ProbeAsync(
        ProbeTarget target, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var watch = Stopwatch.StartNew();

        try
        {
            if (string.Equals(target.Kind, ProbeKinds.Http, StringComparison.Ordinal))
            {
                using var response = await httpClient.GetAsync(
                    BuildUri(target), HttpCompletionOption.ResponseHeadersRead, linked.Token);

                return (int)response.StatusCode < ServerError
                    ? new ProbeOutcome(ProbeStatuses.Up, Elapsed(watch))
                    : new ProbeOutcome(ProbeStatuses.Down, null);
            }

            using var client = new TcpClient();
            await client.ConnectAsync(target.Host, target.Port, linked.Token);

            return new ProbeOutcome(ProbeStatuses.Up, Elapsed(watch));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A refusal, a timeout, a name lookup that failed or a broken response: the port did
            // not answer, which is what the stored status records.
            return new ProbeOutcome(ProbeStatuses.Down, null);
        }
    }

    private static Uri BuildUri(ProbeTarget target)
    {
        var path = string.IsNullOrWhiteSpace(target.HttpPath) ? "/" : target.HttpPath;
        return new UriBuilder("http", target.Host, target.Port, path).Uri;
    }

    private static int Elapsed(Stopwatch watch)
    {
        watch.Stop();
        return (int)watch.ElapsedMilliseconds;
    }
}
