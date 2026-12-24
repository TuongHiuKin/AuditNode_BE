using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Application.Interfaces;
using AuditNode.Infrastructure.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Admin;

/// <summary>
/// The API with the real identity services behind the admin routes.
///
/// The shared fixture swaps both identity interfaces for fakes, which is the right shape for
/// checking endpoint wiring but cannot say whether a rule is actually enforced. This host points
/// the two interfaces back at the real <see cref="IdentityAuthService"/>, so a request goes
/// through the same sign-in, role storage and administrator checks as production.
/// </summary>
public sealed class RealIdentityAdminFactory()
    : AuditNodeWebApplicationFactory(TestDatabase.RequireConnectionString())
{
    /// <summary>The production sign-in budget is 20 a minute per address; a test signs in far more often.</summary>
    public const int AuthPermitLimit = 500;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        // Read while Program builds the pipeline, so it has to arrive as a host setting.
        builder.UseSetting("RateLimiting:AuthPermitLimit", AuthPermitLimit.ToString());

        builder.ConfigureServices(services =>
        {
            // Registered after the fixture's fakes: the last registration wins.
            services.AddScoped<IIdentityAuthService>(provider => provider.GetRequiredService<IdentityAuthService>());
            services.AddScoped<IIdentityAdminService>(provider => provider.GetRequiredService<IdentityAuthService>());
        });
    }
}
