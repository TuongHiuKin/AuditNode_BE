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
    /// Shows where the token would appear: at Information the hosting layer writes the request
    /// line, query string included. This is the state the shipped configuration avoids, and the
    /// reason DEPLOYMENT.md tells operators to keep host logging at Warning.
    /// </summary>
    [Fact]
    public async Task Raising_host_logging_to_information_writes_the_hub_token()
    {
        await using var captured = await CapturedHost.StartAsync(aspNetCoreLevel: LogLevel.Information);

        var token = await captured.Factory.CreateTokenAsync($"log-user-{Guid.NewGuid():N}");
        await NegotiateAsync(captured.Factory, token);

        captured.Logs.Messages.Should().Contain(
            message => message.Contains(token, StringComparison.Ordinal),
            "this is the leak the documentation warns about; if it disappears the guard above proves less");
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

        public static async Task<CapturedHost> StartAsync(LogLevel? aspNetCoreLevel)
        {
            var host = new CapturedHost(new CapturingFactory(aspNetCoreLevel));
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

        public CapturingFactory(LogLevel? aspNetCoreLevel)
            : base(TestDatabase.RequireConnectionString()) => _aspNetCoreLevel = aspNetCoreLevel;

        public CollectingLoggerProvider Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            if (_aspNetCoreLevel is not null)
            {
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Logging:LogLevel:Microsoft.AspNetCore"] = _aspNetCoreLevel.Value.ToString()
                    }));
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
