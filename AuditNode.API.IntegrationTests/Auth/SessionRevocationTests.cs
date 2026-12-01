using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;

namespace AuditNode.API.IntegrationTests.Auth;

/// <summary>
/// Session termination. Before this existed, an access token stayed valid until it expired no
/// matter what happened to the account, so a disabled, deleted, or demoted user kept working
/// for up to fifteen minutes. These tests pin the replacement behaviour: the API re-reads the
/// session on every request.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class SessionRevocationTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    [Fact]
    public async Task A_disabled_user_loses_access_immediately()
    {
        var subject = UniqueSubject("revoke-disabled");
        var token = await factory.CreateTokenAsync(subject);
        using var client = ClientWith(token);
        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        await factory.SetLockedOutAsync(subject);

        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_deleted_user_loses_access_immediately()
    {
        var subject = UniqueSubject("revoke-deleted");
        var token = await factory.CreateTokenAsync(subject);
        using var client = ClientWith(token);
        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        await factory.RemoveIdentityAsync(subject);

        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_security_stamp_change_invalidates_an_existing_token()
    {
        var subject = UniqueSubject("revoke-stamp");
        var token = await factory.CreateTokenAsync(subject);
        using var client = ClientWith(token);
        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        await factory.RotateSecurityStampAsync(subject);

        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_demoted_administrator_loses_admin_routes_immediately()
    {
        var subject = UniqueSubject("revoke-demote");
        var token = await factory.CreateTokenAsync(subject, systemAdmin: true);
        using var client = ClientWith(token);
        (await client.GetAsync("/api/v1/admin/users")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Demotion rotates the stamp, so the token itself stops validating. That is stronger
        // than merely losing the role claim, and it is what makes the change take effect now.
        await factory.SetSystemAdminAsync(subject, false);

        (await client.GetAsync("/api/v1/admin/users")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Signing_out_one_device_leaves_the_other_signed_in()
    {
        var subject = UniqueSubject("revoke-devices");

        // Two sign-ins are two sessions. Revoking a family must be scoped to the device that
        // signed out, otherwise using a laptop would log the phone out too.
        var first = await factory.CreateSessionAsync(subject);
        var second = await factory.CreateSessionAsync(subject);

        using var firstClient = ClientWith(first.AccessToken);
        using var secondClient = ClientWith(second.AccessToken);
        (await firstClient.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await secondClient.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        await factory.RevokeFamilyAsync(first.FamilyId);

        (await firstClient.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await secondClient.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_normal_user_keeps_working_across_restricted_operations()
    {
        // Guard against over-revocation: an ordinary read must not trip the session check just
        // because the caller is not an administrator.
        var subject = UniqueSubject("revoke-normal");
        using var client = ClientWith(await factory.CreateTokenAsync(subject));

        (await client.GetAsync("/api/v1/servers")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/servers")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private HttpClient ClientWith(string token)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string UniqueSubject(string prefix) => $"{prefix}-{Guid.NewGuid():N}";
}
