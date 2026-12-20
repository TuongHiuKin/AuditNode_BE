using System.Collections.Concurrent;
using System.Net;
using AuditNode.API.Hubs;
using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AuditNode.API.IntegrationTests;

/// <summary>
/// The hub's token travels in the query string, because a WebSocket handshake cannot carry an
/// Authorization header. Anything that writes the request line writes the token with it, so the
/// API's own logging configuration is part of the guarantee, not only the proxy's.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ProbeStatusHubLoggingTests
{
    [Fact]
    public async Task The_shipped_log_level_writes_no_hub_token()
    {
        await using var captured = await CapturedHost.StartAsync(aspNetCoreLevel: null);

        var token = await captured.Factory.CreateTokenAsync($"log-user-{Guid.NewGuid():N}");
        await NegotiateAsync(captured.Factory, token);

        captured.Logs.Messages.Should().NotContain(
            message => message.Contains(token, StringComparison.Ordinal),
            "the hub token rides in the query string and must not reach the API log");
    }

    /// <summary>
    /// The guard has to hold when an operator raises logging for troubleshooting: the filter in
    /// Program.cs caps the hosting request-log category whatever configuration says, including a
    /// rule written for that exact category.
    /// </summary>
    [Fact]
    public async Task A_raised_log_level_still_writes_no_hub_token()
    {
        await using var captured = await CapturedHost.StartAsync(
            aspNetCoreLevel: LogLevel.Information,
            hostingDiagnosticsLevel: LogLevel.Information);

        var token = await captured.Factory.CreateTokenAsync($"log-user-{Guid.NewGuid():N}");
        await NegotiateAsync(captured.Factory, token);

        captured.Logs.Messages.Should().NotContain(
            message => message.Contains(token, StringComparison.Ordinal),
            "no log level may put the hub token into the log");

        // Proves the capture worked at Information: a rejected unauthenticated request is logged
        // by the JWT handler at that level, with the path and without any query string.
        using var client = captured.Factory.CreateHttpsClient();
        await client.GetAsync("/api/v1/servers");
        captured.Logs.Messages.Should().Contain(
            message => message.Contains("Rejected /api/v1/servers", StringComparison.Ordinal),
            "otherwise the absence of the token above would prove nothing");
    }

    private static async Task NegotiateAsync(AuditNodeWebApplicationFactory factory, string token)
    {
        using var client = factory.CreateHttpsClient();
        var response = await client.PostAsync(
            $"{ProbeStatusHub.Route}/negotiate?negotiateVersion=1&access_token={Uri.EscapeDataString(token)}",
            null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // The hosting layer writes the request line after the response has been sent.
        await Task.Delay(TimeSpan.FromMilliseconds(300));
    }

    private sealed class CapturedHost : IAsyncDisposable
    {
        private readonly CapturingFactory _factory;

        private CapturedHost(CapturingFactory factory) => _factory = factory;

        public AuditNodeWebApplicationFactory Factory => _factory;
        public CollectingLoggerProvider Logs => _factory.Logs;

        public static async Task<CapturedHost> StartAsync(
            LogLevel? aspNetCoreLevel,
            LogLevel? hostingDiagnosticsLevel = null)
        {
            var host = new CapturedHost(new CapturingFactory(aspNetCoreLevel, hostingDiagnosticsLevel));
            await host._factory.InitializeAsync();
            _ = host._factory.Server;
            return host;
        }

        public async ValueTask DisposeAsync()
        {
            await ((IAsyncLifetime)_factory).DisposeAsync();
        }
    }

    /// <summary>
    /// The same fixture the rest of the suite uses, with a logger provider attached and, when the
    /// caller asks for it, the host logging category set to a different level.
    /// </summary>
    private sealed class CapturingFactory : AuditNodeWebApplicationFactory
    {
        private readonly LogLevel? _aspNetCoreLevel;
        private readonly LogLevel? _hostingDiagnosticsLevel;

        public CapturingFactory(LogLevel? aspNetCoreLevel, LogLevel? hostingDiagnosticsLevel)
            : base(TestDatabase.RequireConnectionString())
        {
            _aspNetCoreLevel = aspNetCoreLevel;
            _hostingDiagnosticsLevel = hostingDiagnosticsLevel;
        }

        public CollectingLoggerProvider Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            if (_aspNetCoreLevel is not null)
            {
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Logging:LogLevel:Microsoft.AspNetCore"] = _aspNetCoreLevel.Value.ToString(),
                        ["Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics"] =
                            _hostingDiagnosticsLevel?.ToString() ?? string.Empty
                    }.Where(entry => entry.Value is { Length: > 0 })
                        .ToDictionary(entry => entry.Key, entry => entry.Value)));
            }

            builder.ConfigureLogging(logging => logging.AddProvider(Logs));
        }
    }

    private sealed class CollectingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CollectingLogger(Messages, categoryName);

        public void Dispose()
        {
        }

        private sealed class CollectingLogger(ConcurrentQueue<string> messages, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                messages.Enqueue($"{category}: {formatter(state, exception)}");
        }
    }
}
