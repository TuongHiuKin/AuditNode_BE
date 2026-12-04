using System.Net;
using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;

namespace AuditNode.API.IntegrationTests.Security;

/// <summary>
/// Per-user limits must key on the user. Reading the claim under the wrong name made every
/// partition an address partition — two people behind one NAT then shared a single import budget,
/// and the limit looked correct in any test that used one identity.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class PerUserLimitPartitionTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    /// <summary>
    /// The share-options endpoint is limited per user at 30 a minute and needs no request body, so
    /// it is the cheapest way to observe the partition. Two identities, same address: exhausting
    /// one must leave the other with its own budget.
    /// </summary>
    [Fact]
    public async Task Two_users_on_the_same_address_do_not_share_a_limit()
    {
        var first = $"partition-a-{Guid.NewGuid():N}";
        var second = $"partition-b-{Guid.NewGuid():N}";
        var label = Guid.NewGuid();

        using var clientA = factory.CreateHttpsClient();
        clientA.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await factory.CreateTokenAsync(first));

        using var clientB = factory.CreateHttpsClient();
        clientB.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await factory.CreateTokenAsync(second));

        // Spend past the 30-a-minute budget as the first user. The label does not have to exist:
        // the limiter runs before the controller.
        for (var request = 0; request < 31; request++)
            await clientA.GetAsync($"/api/v1/labels/{label}/share-options?search=abc");

        var exhausted = await clientA.GetAsync($"/api/v1/labels/{label}/share-options?search=abc");
        exhausted.StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
            "the first user has spent their own budget");

        // The second user has never made a request. If the partition were the address, they would
        // be refused too.
        var other = await clientB.GetAsync($"/api/v1/labels/{label}/share-options?search=abc");
        other.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests,
            "a second user on the same address must keep their own budget");
    }
}
