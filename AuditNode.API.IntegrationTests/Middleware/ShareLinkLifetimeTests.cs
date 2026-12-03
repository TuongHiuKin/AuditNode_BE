using AuditNode.Infrastructure.Services;
using FluentAssertions;

namespace AuditNode.API.IntegrationTests.Middleware;

/// <summary>
/// A share link is a bearer credential that cannot be recalled once forwarded, so the lifetime a
/// caller may request is bounded. The end-to-end refusal is covered in the fullstack suite; this
/// pins the constant those tests and the client both assume.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ShareLinkLifetimeTests
{
    [Fact]
    public void The_maximum_lifetime_is_thirty_days() =>
        ShareTokenService.MaximumLifetime.Should().Be(TimeSpan.FromDays(30));
}
