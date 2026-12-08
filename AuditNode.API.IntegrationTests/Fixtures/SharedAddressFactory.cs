using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Fixtures;

/// <summary>
/// A host where every request arrives from one address, so two signed-in callers can be placed
/// behind the same address and their budgets compared.
/// </summary>
public sealed class SharedAddressFactory()
    : AuditNodeWebApplicationFactory(TestDatabase.RequireConnectionString())
{
    /// <summary>The single address every request in this fixture arrives from.</summary>
    public const string SharedAddress = "203.0.113.42";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter>(new RemoteAddressStartupFilter(SharedAddress)));
    }
}
