using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Fixtures;

/// <summary>
/// The same host with a known transport address and a trusted-proxy list, because forwarded
/// headers are only honoured when the peer that sent them is one of the configured proxies.
/// </summary>
public sealed class ForwardedHeadersFactory()
    : AuditNodeWebApplicationFactory(TestDatabase.RequireConnectionString())
{
    /// <summary>The peer address every request arrives from unless a test overrides it.</summary>
    public const string PeerAddress = "10.1.0.1";

    /// <summary>The one proxy the API is told to trust.</summary>
    public const string TrustedProxy = "10.1.0.2";

    /// <summary>Small enough to exhaust in a test, still the same policy shape as production.</summary>
    public const int AuthPermitLimit = 3;

    /// <summary>A name outside the loopback range, which HSTS skips by default.</summary>
    public const string PublicHost = "api.auditnode.test";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        // These two are read while Program builds the pipeline, before ConfigureAppConfiguration
        // sources are merged, so they have to arrive as host settings.
        builder.UseSetting("ReverseProxy:TrustedProxies:0", TrustedProxy);
        builder.UseSetting("RateLimiting:AuthPermitLimit", AuthPermitLimit.ToString());

        // Host filtering reads the merged configuration, where the shared fixture already listed
        // the loopback hosts; this source is added last and therefore replaces that value.
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["AllowedHosts"] = $"localhost;127.0.0.1;{PublicHost}"
            }));

        builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter>(new RemoteAddressStartupFilter(PeerAddress)));
    }

    /// <summary>A client on plain http, so the forwarded scheme is what the pipeline sees.</summary>
    public HttpClient CreatePlainHttpClient() => CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("http://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = true
    });
}
