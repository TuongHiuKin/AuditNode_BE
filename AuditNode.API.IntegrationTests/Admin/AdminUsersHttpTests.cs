using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Admin;

/// <summary>
/// User administration over HTTP with real sign-in and the real identity service: every request
/// signs in through <c>/api/v1/auth/login</c> and carries the access token those rules hand out.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class AdminUsersHttpTests(RealIdentityAdminFactory factory)
    : IClassFixture<RealIdentityAdminFactory>
{
    private const string Users = "/api/v1/admin/users";

    // ---------------- Rule 1: an administrator cannot act on the own account ----------------

    [Fact]
    public async Task Locking_the_own_account_is_refused_with_self_action()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "self-lock", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, "self-lock-keeper", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var response = await client.PutAsJsonAsync($"{Users}/{actor.Id}/status", new { enabled = false });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await ReadJsonAsync(response);
        CodeOf(body).Should().Be("self_action");
        body.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
        (await AdminUserTestData.ReadAsync(factory.Services, actor.Id))!.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Demoting_the_own_account_is_refused_with_self_action()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "self-demote", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, "self-demote-keeper", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var response = await client.PutAsJsonAsync($"{Users}/{actor.Id}/roles", new { systemAdmin = false });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await ReadJsonAsync(response);
        CodeOf(body).Should().Be("self_action");
        body.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
        (await AdminUserTestData.ReadAsync(factory.Services, actor.Id))!.IsSystemAdmin.Should().BeTrue();
    }

    [Fact]
    public async Task Deleting_the_own_account_is_refused_with_self_action()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "self-delete", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, "self-delete-keeper", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var response = await client.DeleteAsync($"{Users}/{actor.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await ReadJsonAsync(response);
        CodeOf(body).Should().Be("self_action");
        body.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
        (await AdminUserTestData.ReadAsync(factory.Services, actor.Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task Unlocking_the_own_account_is_allowed()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "self-unlock", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var response = await client.PutAsJsonAsync($"{Users}/{actor.Id}/status", new { enabled = true });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AdminUserTestData.ReadAsync(factory.Services, actor.Id))!.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Keeping_the_own_role_is_allowed()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "self-role", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var response = await client.PutAsJsonAsync($"{Users}/{actor.Id}/roles", new { systemAdmin = true });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AdminUserTestData.ReadAsync(factory.Services, actor.Id))!.IsSystemAdmin.Should().BeTrue();
    }

    // ---------------- Rule 2: administrators may act on each other ----------------

    [Fact]
    public async Task An_administrator_can_lock_another_administrator()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "can-lock", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, "can-lock-keeper", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "locked-by-peer", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}/status", new { enabled = false });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AdminUserTestData.ReadAsync(factory.Services, target.Id))!.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task An_administrator_can_demote_another_administrator()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "can-demote", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, "can-demote-keeper", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "demoted-by-peer", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}/roles", new { systemAdmin = false });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var state = await AdminUserTestData.ReadAsync(factory.Services, target.Id);
        state!.IsSystemAdmin.Should().BeFalse();
        state.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task An_administrator_can_delete_another_administrator()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "can-delete", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, "can-delete-keeper", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "deleted-by-peer", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var response = await client.DeleteAsync($"{Users}/{target.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AdminUserTestData.ReadAsync(factory.Services, target.Id)).Should().BeNull();
    }

    // ---------------- Rule 5: a stable code next to every 409 ----------------

    [Fact]
    public async Task Deleting_a_user_who_still_owns_catalog_data_is_refused_with_owns_catalog()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "owns-catalog", systemAdmin: true);
        var owner = await AdminUserTestData.CreateAccountAsync(factory.Services, "catalog-owner");
        await SeedOwnedExternalServiceAsync(owner.Id);
        using var client = await SignInAsync(actor);

        var response = await client.DeleteAsync($"{Users}/{owner.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await ReadJsonAsync(response);
        CodeOf(body).Should().Be("owns_catalog");
        body.GetProperty("error").GetString().Should()
            .Be("This user still owns catalog data. Delete or transfer it first, or lock the account instead.");
        (await AdminUserTestData.ReadAsync(factory.Services, owner.Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task Creating_a_duplicate_username_is_refused_with_identity_exists_and_creates_nothing()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "dup-create", systemAdmin: true);
        var existing = await AdminUserTestData.CreateAccountAsync(factory.Services, "dup-owner");
        using var client = await SignInAsync(actor);
        var otherEmail = $"{AdminUserTestData.Unique("dup-second")}@example.test";

        var response = await client.PostAsJsonAsync(Users, new
        {
            username = existing.Username,
            email = otherEmail,
            password = AdminUserTestData.Password,
            systemAdmin = true,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        CodeOf(await ReadJsonAsync(response)).Should().Be("identity_exists");
        (await AdminUserTestData.ReadByEmailAsync(factory.Services, otherEmail)).Should().BeNull(
            "a refused create must not leave a half-created account behind");
        (await AdminUserTestData.ReadAsync(factory.Services, existing.Id))!.IsSystemAdmin.Should().BeFalse(
            "the refused create must not touch the account that already holds the name");
    }

    [Fact]
    public async Task Editing_with_a_taken_username_is_refused_with_identity_exists_and_stores_nothing()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-dup-name", systemAdmin: true);
        var taken = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-name-taken");
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-name-target");
        using var client = await SignInAsync(actor);
        var newEmail = $"{AdminUserTestData.Unique("edit-name")}@example.test";

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = taken.Username, email = newEmail });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        CodeOf(await ReadJsonAsync(response)).Should().Be("identity_exists");
        var state = await AdminUserTestData.ReadAsync(factory.Services, target.Id);
        state!.Username.Should().Be(target.Username, "nothing is stored when one of the two fields is refused");
        state.Email.Should().Be(target.Email, "nothing is stored when one of the two fields is refused");
    }

    [Fact]
    public async Task Editing_with_a_taken_email_is_refused_with_identity_exists_and_stores_nothing()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-dup-mail", systemAdmin: true);
        var taken = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-mail-taken");
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-mail-target");
        using var client = await SignInAsync(actor);
        var newUsername = AdminUserTestData.Unique("edit-mail");

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = newUsername, email = taken.Email });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        CodeOf(await ReadJsonAsync(response)).Should().Be("identity_exists");
        var state = await AdminUserTestData.ReadAsync(factory.Services, target.Id);
        state!.Username.Should().Be(target.Username, "nothing is stored when one of the two fields is refused");
        state.Email.Should().Be(target.Email, "nothing is stored when one of the two fields is refused");
    }

    // ---------------- Rule 3: a new account is created with a role ----------------

    [Fact]
    public async Task Creating_an_administrator_creates_the_account_and_grants_the_role()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "create-role", systemAdmin: true);
        using var client = await SignInAsync(actor);
        var username = AdminUserTestData.Unique("created-admin");
        var email = $"{username}@example.test";

        var response = await client.PostAsJsonAsync(Users, new
        {
            username,
            email,
            password = AdminUserTestData.Password,
            systemAdmin = true,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var state = await AdminUserTestData.ReadByNameAsync(factory.Services, username);
        state.Should().NotBeNull();
        state!.IsSystemAdmin.Should().BeTrue();
        state.Enabled.Should().BeTrue();
        state.EmailConfirmed.Should().BeTrue();

        // The granted role is real: the new administrator can administer.
        using var createdClient = await SignInAsync(new TestAccount(state.Id, username, email));
        var list = await createdClient.GetAsync($"{Users}?max=1");
        list.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Creating_a_user_without_the_role_creates_a_normal_user()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "create-plain", systemAdmin: true);
        using var client = await SignInAsync(actor);
        var username = AdminUserTestData.Unique("created-plain");
        var email = $"{username}@example.test";

        var response = await client.PostAsJsonAsync(Users, new
        {
            username,
            email,
            password = AdminUserTestData.Password,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await AdminUserTestData.ReadByNameAsync(factory.Services, username))!.IsSystemAdmin.Should().BeFalse();
    }

    [Fact]
    public async Task Creating_with_an_invalid_password_answers_400_per_field_and_creates_nothing()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "create-weak", systemAdmin: true);
        using var client = await SignInAsync(actor);
        var username = AdminUserTestData.Unique("weak-password");

        var response = await client.PostAsJsonAsync(Users, new
        {
            username,
            email = $"{username}@example.test",
            password = "short",
            systemAdmin = true,
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        HasFieldError(problem, "password").Should().BeTrue("a weak password is answered per field");
        (await AdminUserTestData.ReadByNameAsync(factory.Services, username)).Should().BeNull();
    }

    // ---------------- Rule 4: username and email can be edited ----------------

    [Fact]
    public async Task Editing_username_and_email_answers_204_and_stores_both()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-both", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-both-user");
        using var client = await SignInAsync(actor);
        var newUsername = AdminUserTestData.Unique("edit-both-new");
        var newEmail = $"{newUsername}@example.test";

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = newUsername, email = newEmail });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var state = await AdminUserTestData.ReadAsync(factory.Services, target.Id);
        state!.Username.Should().Be(newUsername);
        state.Email.Should().Be(newEmail);
        state.EmailConfirmed.Should().BeTrue("the edit does not un-confirm the address");
    }

    [Fact]
    public async Task Editing_without_a_username_answers_400_with_a_username_field_error()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-no-name", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-no-name-user");
        using var client = await SignInAsync(actor);

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = " ", email = $"{AdminUserTestData.Unique("edit-no-name")}@example.test" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        HasFieldError(problem, "username").Should().BeTrue("the refusal names the username field");
        (await AdminUserTestData.ReadAsync(factory.Services, target.Id))!.Username.Should().Be(target.Username);
    }

    [Fact]
    public async Task Editing_without_an_email_answers_400_with_an_email_field_error()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-no-mail", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-no-mail-user");
        using var client = await SignInAsync(actor);

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = AdminUserTestData.Unique("edit-no-mail-new"), email = " " });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        HasFieldError(problem, "email").Should().BeTrue("the refusal names the email field");
        (await AdminUserTestData.ReadAsync(factory.Services, target.Id))!.Email.Should().Be(target.Email);
    }

    [Fact]
    public async Task Editing_with_an_invalid_username_answers_400_with_a_username_field_error()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-bad-name", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-bad-name-user");
        using var client = await SignInAsync(actor);
        var newEmail = $"{AdminUserTestData.Unique("edit-bad-name")}@example.test";

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = "bad name!", email = newEmail });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        HasFieldError(problem, "username").Should().BeTrue("the refusal names the username field");
        (await AdminUserTestData.ReadAsync(factory.Services, target.Id))!.Username.Should().Be(target.Username);
    }

    [Fact]
    public async Task Editing_an_unknown_user_answers_404()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-missing", systemAdmin: true);
        using var client = await SignInAsync(actor);
        var newUsername = AdminUserTestData.Unique("edit-missing-new");

        var response = await client.PutAsJsonAsync($"{Users}/{Guid.NewGuid()}", new
        {
            username = newUsername,
            email = $"{newUsername}@example.test",
        });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Editing_the_own_account_is_allowed()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-self", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-self-keeper", systemAdmin: true);
        using var client = await SignInAsync(actor);
        var newUsername = AdminUserTestData.Unique("edit-self-new");

        var response = await client.PutAsJsonAsync($"{Users}/{actor.Id}",
            new { username = newUsername, email = $"{newUsername}@example.test" });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AdminUserTestData.ReadAsync(factory.Services, actor.Id))!.Username.Should().Be(newUsername);
    }

    [Fact]
    public async Task An_edited_account_keeps_its_session_and_the_next_access_token_carries_the_new_name()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-session", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-session-keeper", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-session-user");
        using var adminClient = await SignInAsync(actor);
        using var targetClient = await SignInAsync(target);
        var newUsername = AdminUserTestData.Unique("edit-session-new");
        var newEmail = $"{newUsername}@example.test";

        var response = await adminClient.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = newUsername, email = newEmail });
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // The session the user already holds keeps working: the edit is not a sign-out.
        var me = await targetClient.GetAsync("/api/v1/auth/me");
        me.StatusCode.Should().Be(HttpStatusCode.OK);

        // The refresh token stays valid, and the token it hands out names the account as it is now.
        var refreshed = await targetClient.PostAsync("/api/v1/auth/refresh", content: null);
        refreshed.StatusCode.Should().Be(HttpStatusCode.OK);
        var accessToken = (await ReadJsonAsync(refreshed)).GetProperty("accessToken").GetString();

        using var next = factory.CreateHttpsClient();
        next.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var nextMe = await next.GetAsync("/api/v1/auth/me");
        nextMe.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadJsonAsync(nextMe);
        body.GetProperty("username").GetString().Should().Be(newUsername);
        body.GetProperty("email").GetString().Should().Be(newEmail);
    }

    [Fact]
    public async Task A_normal_user_cannot_edit_users()
    {
        var other = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-forbidden-other");
        var normal = await AdminUserTestData.CreateAccountAsync(factory.Services, "edit-forbidden-user");
        using var normalClient = await SignInAsync(normal);
        var newUsername = AdminUserTestData.Unique("edit-forbidden-new");

        var response = await normalClient.PutAsJsonAsync($"{Users}/{other.Id}",
            new { username = newUsername, email = $"{newUsername}@example.test" });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AdminUserTestData.ReadAsync(factory.Services, other.Id))!.Username.Should().Be(other.Username);
    }

    // ---------------- helpers ----------------

    private async Task<HttpClient> SignInAsync(TestAccount account)
    {
        var client = factory.CreateHttpsClient();
        using var content = JsonContent.Create(new { username = account.Username, password = AdminUserTestData.Password });
        var response = await client.PostAsync("/api/v1/auth/login", content);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "signing in is how every test in this class obtains a token");
        var token = (await ReadJsonAsync(response)).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task SeedOwnedExternalServiceAsync(string ownerId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.ExternalServices.Add(new ExternalService
        {
            Id = Guid.NewGuid(),
            OwnerUserId = ownerId,
            Name = "Owner's service",
            Kind = "SaaS",
            Environment = "Test",
        });
        await database.SaveChangesAsync();
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement;
    }

    private static string? CodeOf(JsonElement body) =>
        body.TryGetProperty("code", out var code) ? code.GetString() : null;

    /// <summary>
    /// A validation answer names the offending input. The field key is read without regard to
    /// case: the request validators answer with the property name and the identity layer with the
    /// lower-case field name, and the two are the same field to a caller.
    /// </summary>
    private static bool HasFieldError(JsonElement problem, string field) =>
        problem.TryGetProperty("errors", out var errors) &&
        errors.ValueKind == JsonValueKind.Object &&
        errors.EnumerateObject().Any(property =>
            string.Equals(property.Name, field, StringComparison.OrdinalIgnoreCase));
}
