using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AuditNode.Tests.Runtime;

/// <summary>
/// A socket on 127.0.0.1 that records what it accepted, so a probe can be measured without
/// leaving the machine. Every instance binds port 0, so tests can run side by side.
/// </summary>
internal sealed class LocalListener : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _arrivals = new(0);
    private readonly List<TcpClient> _clients = [];
    private readonly Func<TcpClient, CancellationToken, Task> _onAccept;
    private readonly Task _acceptLoop;
    private bool _disposed;
    private int _accepted;
    private int _active;
    private int _maxConcurrent;

    public LocalListener(Func<TcpClient, CancellationToken, Task> onAccept)
    {
        _onAccept = onAccept;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    /// <summary>Port the socket listens on.</summary>
    public int Port { get; }

    /// <summary>How many connections arrived.</summary>
    public int Accepted => Volatile.Read(ref _accepted);

    /// <summary>Most connections this socket held at the same time.</summary>
    public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

    /// <summary>
    /// Waits until the accept loop has recorded <paramref name="count"/> connections, or the
    /// bound elapses. The loop raises the counter on its own thread, so a client that already
    /// saw the connection complete can read the counter before it is updated.
    /// </summary>
    public async Task<bool> WaitForAcceptedAsync(int count, TimeSpan bound)
    {
        var deadline = DateTime.UtcNow + bound;
        while (Accepted < count)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return false;
            if (!await _arrivals.WaitAsync(remaining)) return false;
        }

        return true;
    }

    /// <summary>Accepts a connection and closes it again, which is what a TCP probe needs.</summary>
    public static LocalListener Closing() =>
        new((client, _) =>
        {
            client.Dispose();
            return Task.CompletedTask;
        });

    /// <summary>Accepts a connection, holds it for a moment, then closes it.</summary>
    public static LocalListener Holding(TimeSpan hold) =>
        new(async (client, token) =>
        {
            try
            {
                await Task.Delay(hold, token);
            }
            catch (OperationCanceledException)
            {
                // The listener is shutting down.
            }
            finally
            {
                client.Dispose();
            }
        });

    /// <summary>Accepts a connection and never writes a response, so a HTTP probe has to time out.</summary>
    public static LocalListener Silent() =>
        new(async (_, token) => await Task.Delay(Timeout.InfiniteTimeSpan, token));

    /// <summary>Answers one HTTP request with the given status code, then closes.</summary>
    public static LocalListener Answering(HttpStatusCode status) =>
        new((client, token) => AnswerAsync(client, token, status, TimeSpan.Zero));

    /// <summary>Reads the request, keeps the connection open for a moment, then answers.</summary>
    public static LocalListener DelayedAnswer(TimeSpan delay, HttpStatusCode status) =>
        new((client, token) => AnswerAsync(client, token, status, delay));

    /// <summary>A port nothing listens on, taken by binding and releasing it.</summary>
    public static int ClosedPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop;
        }
        catch (Exception)
        {
            // The listener is being torn down; a pending accept is expected.
        }

        lock (_clients)
        {
            foreach (var client in _clients) client.Dispose();
        }

        _stop.Dispose();
        _arrivals.Dispose();
    }

    private static async Task AnswerAsync(
        TcpClient client, CancellationToken token, HttpStatusCode status, TimeSpan delay)
    {
        await using var stream = client.GetStream();
        await ReadRequestAsync(stream, token);

        if (delay > TimeSpan.Zero) await Task.Delay(delay, token);

        var reason = status.ToString();
        var response = $"HTTP/1.1 {(int)status} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
        await stream.FlushAsync(token);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }

            Interlocked.Increment(ref _accepted);
            _arrivals.Release();
            lock (_clients) _clients.Add(client);
            _ = HandleAsync(client, _stop.Token);
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken token)
    {
        var active = Interlocked.Increment(ref _active);
        var highest = Volatile.Read(ref _maxConcurrent);
        while (active > highest && Interlocked.CompareExchange(ref _maxConcurrent, active, highest) != highest)
        {
            highest = Volatile.Read(ref _maxConcurrent);
        }

        try
        {
            await _onAccept(client, token);
        }
        catch (Exception)
        {
            // A probe that disconnects early is not a listener failure.
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    private static async Task ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[1024];
        var text = new StringBuilder();

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), token);
            if (read == 0) return;

            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            var received = text.ToString();
            if (received.EndsWith("\r\n\r\n", StringComparison.Ordinal) ||
                received.EndsWith("\n\n", StringComparison.Ordinal))
            {
                return;
            }
        }
    }
}
