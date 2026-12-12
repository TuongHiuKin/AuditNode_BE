using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Fixtures;

/// <summary>
/// The API behind a proxy that is configured as a network range rather than a single address,
/// which is how container orchestrators usually describe a proxy pool.
/// </summary>
public sealed class CidrTrustedProxyFactory()
    : AuditNodeWebApplicationFactory(TestDatabase.RequireConnectionString())
{
    /// <summary>The range the API is told to trust.</summary>
    public const string TrustedProxyRange = "10.1.0.0/24";

    /// <summary>A peer that falls inside <see cref="TrustedProxyRange"/>.</summary>
    public const string PeerInsideRange = "10.1.0.1";

    /// <summary>Small enough to exhaust in a test, still the same policy shape as production.</summary>
    public const int AuthPermitLimit = 3;

    /// <summary>A name outside the loopback range, which HSTS skips by default.</summary>
    public const string PublicHost = "api.auditnode.test";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        // Read while Program builds the pipeline, before ConfigureAppConfiguration sources merge.
        builder.UseSetting("ReverseProxy:TrustedProxies:0", TrustedProxyRange);
        builder.UseSetting("RateLimiting:AuthPermitLimit", AuthPermitLimit.ToString());

        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["AllowedHosts"] = $"localhost;127.0.0.1;{PublicHost}"
            }));

        builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter>(new RemoteAddressStartupFilter(PeerInsideRange)));
    }

    /// <summary>A client on plain http, so a forwarded scheme is what the pipeline sees.</summary>
    public HttpClient CreatePlainHttpClient() => CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("http://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = true
    });
}
