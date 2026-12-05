using System.Net;
using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;

namespace AuditNode.API.IntegrationTests.Auth;

/// <summary>
/// A stranger must not be able to end someone else's session by failing to sign in as them.
///
/// Password guessing is a real threat, but the defence cannot be "lock the account": an attacker
/// who knows a username would then be able to lock its owner out on demand, from any address, as
/// often as they like. The budget has to be per attacker, and a request carrying a valid token must
/// stay valid no matter how many wrong passwords arrive elsewhere.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class LockoutEndDoesNotEndSessionsTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    /// <summary>
    /// The account-level lock is what an attacker can trigger: ten failed attempts from anywhere
    /// set LockoutEnd, and the token check used to read that as "this user is disabled". The
    /// victim's next request then failed with 401 even though their session was never in question.
    /// </summary>
    [Fact]
    public async Task An_account_lock_set_by_failed_attempts_does_not_invalidate_a_valid_token()
    {
        var subject = $"lockout-{Guid.NewGuid():N}";
        var token = await factory.CreateTokenAsync(subject);

        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Exactly what Identity writes after MaxFailedAccessAttempts wrong passwords.
        await factory.SetLockoutEndAsync(subject, DateTimeOffset.UtcNow.AddMinutes(5));

        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK,
            "a failed sign-in elsewhere must not revoke a session the owner already holds");
    }

    /// <summary>
    /// The administrative flag is the one that must end a session, and it still does: the fix
    /// separates the two meanings, it does not drop the check.
    /// </summary>
    [Fact]
    public async Task A_disabled_account_still_loses_access()
    {
        var subject = $"lockout-disabled-{Guid.NewGuid():N}";
        var token = await factory.CreateTokenAsync(subject);

        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        await factory.SetLockedOutAsync(subject);

        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
