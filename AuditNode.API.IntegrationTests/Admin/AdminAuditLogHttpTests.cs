using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Identity;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AuditNode.API.IntegrationTests.Admin;

/// <summary>
/// The administrative audit log on PostgreSQL, read and written through HTTP with real sign-in:
/// one entry per recorded action, none for a refused or empty change, the change and its entry in
/// one transaction, the stored names after a deletion, grants changed by an administrator,
/// ordering, paging, both filters, the access rights, the read-only route, and no secret stored.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class AdminAuditLogHttpTests(RealIdentityAdminFactory factory)
    : IClassFixture<RealIdentityAdminFactory>
{
    private const string AuditLog = "/api/v1/admin/audit-log";
    private const string Users = "/api/v1/admin/users";

    // ---------------- one entry per action ----------------

    [Fact]
    public async Task Creating_a_normal_user_records_one_user_created_entry_with_role_user()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-create-user", systemAdmin: true);
        using var client = await SignInAsync(actor);
        var username = AdminUserTestData.Unique("audit-new-user");

        var response = await client.PostAsJsonAsync(Users, new
        {
            username,
            email = $"{username}@example.test",
            password = AdminUserTestData.Password,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await AdminUserTestData.ReadByNameAsync(factory.Services, username);

        var entry = (await AuditLogForAsync(client, actor)).Should().ContainSingle().Which;
        entry.Id.Should().NotBeNullOrWhiteSpace();
        entry.At.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
        entry.Action.Should().Be("user_created");
        entry.ActorUserId.Should().Be(actor.Id);
        entry.ActorUsername.Should().Be(actor.Username);
        entry.TargetUserId.Should().Be(created!.Id);
        entry.TargetUsername.Should().Be(username);
        entry.Details.Should().BeEquivalentTo(new Dictionary<string, string?> { ["role"] = "user" });
    }

    [Fact]
    public async Task Creating_an_administrator_records_one_user_created_entry_with_role_admin()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-create-admin", systemAdmin: true);
        using var client = await SignInAsync(actor);
        var username = AdminUserTestData.Unique("audit-new-admin");

        var response = await client.PostAsJsonAsync(Users, new
        {
            username,
            email = $"{username}@example.test",
            password = AdminUserTestData.Password,
            systemAdmin = true,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await AdminUserTestData.ReadByNameAsync(factory.Services, username);

        var entry = (await AuditLogForAsync(client, actor)).Should().ContainSingle().Which;
        entry.Action.Should().Be("user_created");
        entry.TargetUserId.Should().Be(created!.Id);
        entry.TargetUsername.Should().Be(username);
        entry.Details.Should().BeEquivalentTo(new Dictionary<string, string?> { ["role"] = "admin" });
    }

    [Fact]
    public async Task Editing_username_and_email_records_one_user_updated_entry_without_the_address()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-edit-both", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-edit-both-user");
        using var client = await SignInAsync(actor);
        var newUsername = AdminUserTestData.Unique("audit-edited");
        var newEmail = $"{newUsername}@example.test";

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = newUsername, email = newEmail });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var entry = (await AuditLogForAsync(client, actor)).Should().ContainSingle().Which;
        entry.Action.Should().Be("user_updated");
        entry.ActorUserId.Should().Be(actor.Id);
        entry.ActorUsername.Should().Be(actor.Username);
        entry.TargetUserId.Should().Be(target.Id);
        // The entry is written as the name changes, so the stored copy is one side of the edit.
        new[] { target.Username, newUsername }.Should().Contain(entry.TargetUsername);
        entry.Details.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["usernameFrom"] = target.Username,
            ["usernameTo"] = newUsername,
            ["emailChanged"] = "true",
        });
    }

    [Fact]
    public async Task Editing_only_the_username_records_no_email_changed_detail()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-edit-name", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-edit-name-user");
        using var client = await SignInAsync(actor);
        var newUsername = AdminUserTestData.Unique("audit-renamed");

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = newUsername, email = target.Email });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var entry = (await AuditLogForAsync(client, actor)).Should().ContainSingle().Which;
        entry.Action.Should().Be("user_updated");
        entry.TargetUserId.Should().Be(target.Id);
        entry.Details.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["usernameFrom"] = target.Username,
            ["usernameTo"] = newUsername,
        });
    }

    [Fact]
    public async Task Editing_only_the_email_records_email_changed_without_the_username_pair()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-edit-mail", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-edit-mail-user");
        using var client = await SignInAsync(actor);
        var newEmail = $"{AdminUserTestData.Unique("audit-address")}@example.test";

        var response = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = target.Username, email = newEmail });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var entry = (await AuditLogForAsync(client, actor)).Should().ContainSingle().Which;
        entry.Action.Should().Be("user_updated");
        entry.TargetUserId.Should().Be(target.Id);
        entry.TargetUsername.Should().Be(target.Username);
        entry.Details.Should().BeEquivalentTo(new Dictionary<string, string?> { ["emailChanged"] = "true" });
    }

    [Fact]
    public async Task Locking_and_unlocking_record_one_entry_each_without_details()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-lock", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-lock-user");
        using var client = await SignInAsync(actor);

        (await client.PutAsJsonAsync($"{Users}/{target.Id}/status", new { enabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PutAsJsonAsync($"{Users}/{target.Id}/status", new { enabled = true }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var entries = await AuditLogForAsync(client, actor);
        entries.Select(entry => entry.Action).Should().Equal("user_unlocked", "user_locked");
        entries.Should().OnlyContain(entry => entry.Details == null);
        entries.Should().OnlyContain(entry => entry.ActorUserId == actor.Id && entry.ActorUsername == actor.Username);
        entries.Should().OnlyContain(entry => entry.TargetUserId == target.Id && entry.TargetUsername == target.Username);
        entries[0].At.Should().BeOnOrAfter(entries[1].At);
    }

    [Fact]
    public async Task Granting_and_revoking_the_administrator_role_record_one_entry_each_without_details()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-role", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-role-user");
        using var client = await SignInAsync(actor);

        (await client.PutAsJsonAsync($"{Users}/{target.Id}/roles", new { systemAdmin = true }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PutAsJsonAsync($"{Users}/{target.Id}/roles", new { systemAdmin = false }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var entries = await AuditLogForAsync(client, actor);
        entries.Select(entry => entry.Action).Should().Equal("admin_revoked", "admin_granted");
        entries.Should().OnlyContain(entry => entry.Details == null);
        entries.Should().OnlyContain(entry => entry.TargetUserId == target.Id && entry.TargetUsername == target.Username);
    }

    [Fact]
    public async Task Deleting_a_user_records_one_user_deleted_entry_without_details()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-delete", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-delete-user");
        using var client = await SignInAsync(actor);

        (await client.DeleteAsync($"{Users}/{target.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var entry = (await AuditLogForAsync(client, actor)).Should().ContainSingle().Which;
        entry.Action.Should().Be("user_deleted");
        entry.ActorUserId.Should().Be(actor.Id);
        entry.ActorUsername.Should().Be(actor.Username);
        entry.TargetUserId.Should().Be(target.Id);
        entry.TargetUsername.Should().Be(target.Username);
        entry.Details.Should().BeNull();
    }

    [Fact]
    public async Task The_actor_name_is_read_from_the_identity_store_not_from_the_token()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-stale-token", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-stale-token-user");
        using var client = await SignInAsync(actor);
        var newName = AdminUserTestData.Unique("audit-stale-renamed");

        // The account keeps its session across an edit, so the token keeps the name it was minted with.
        var rename = await client.PutAsJsonAsync($"{Users}/{actor.Id}",
            new { username = newName, email = $"{newName}@example.test" });
        rename.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var lockResponse = await client.PutAsJsonAsync($"{Users}/{target.Id}/status", new { enabled = false });
        lockResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var entries = await ReadAuditLogAsync(client, $"?user={Uri.EscapeDataString(newName)}&max=100");
        var locked = entries.Should().ContainSingle(entry => entry.Action == "user_locked").Which;
        locked.ActorUserId.Should().Be(actor.Id);
        locked.ActorUsername.Should().Be(newName,
            "the actor name is a copy from the identity store, not the name the token carries");
        locked.TargetUserId.Should().Be(target.Id);
        locked.TargetUsername.Should().Be(target.Username);
    }

    // ---------------- grants ----------------

    [Fact]
    public async Task An_administrator_changing_a_grant_for_another_user_records_three_entries()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-grant", systemAdmin: true);
        var owner = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-grant-owner");
        var grantee = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-grant-ee");
        var label = await SeedLabelAsync(owner, "tier", "gold");
        using var client = await SignInAsync(actor);

        var createResponse = await client.PostAsJsonAsync(
            $"/api/v1/admin/users/{owner.Id}/grants?labelId={label.Id}",
            new { granteeUserId = grantee.Id, permission = "viewer" });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await ReadJsonAsync(createResponse);
        var grantId = created.GetProperty("id").GetGuid();
        created.GetProperty("version").GetInt64().Should().Be(1);

        var updateResponse = await client.PutAsJsonAsync(
            $"/api/v1/admin/users/{owner.Id}/grants/{grantId}?labelId={label.Id}",
            new { permission = "editor", version = 1 });
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updatedVersion = (await ReadJsonAsync(updateResponse)).GetProperty("version").GetInt64();

        var revokeResponse = await client.DeleteAsync(
            $"/api/v1/admin/users/{owner.Id}/grants/{grantId}?labelId={label.Id}&version={updatedVersion}");
        revokeResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var entries = await AuditLogForAsync(client, actor);
        entries.Select(entry => entry.Action).Should().Equal(
            "grant_revoked", "grant_updated", "grant_created");
        entries.Should().OnlyContain(entry =>
            entry.ActorUserId == actor.Id &&
            entry.ActorUsername == actor.Username &&
            entry.TargetUserId == owner.Id &&
            entry.TargetUsername == owner.Username);
        entries[0].Details.Should().BeEquivalentTo(GrantDetails(grantee.Username, "editor"));
        entries[1].Details.Should().BeEquivalentTo(GrantDetails(grantee.Username, "editor"));
        entries[2].Details.Should().BeEquivalentTo(GrantDetails(grantee.Username, "viewer"));
    }

    [Fact]
    public async Task An_owner_sharing_the_own_label_records_no_entry()
    {
        var owner = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-owner-share");
        var grantee = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-owner-ee");
        var label = await SeedLabelAsync(owner, "team", "blue");
        using var client = await SignInAsync(owner);

        var createResponse = await client.PostAsJsonAsync($"/api/v1/labels/{label.Id}/grants",
            new { granteeUserId = grantee.Id, permission = "viewer" });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await ReadJsonAsync(createResponse);
        var grantId = created.GetProperty("id").GetGuid();

        var revokeResponse = await client.DeleteAsync($"/api/v1/labels/{label.Id}/grants/{grantId}?version=1");
        revokeResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await EntryCountByActorAsync(owner.Id)).Should().Be(0,
            "only a change an administrator makes in another user's catalog is recorded");
    }

    // ---------------- refused and empty changes ----------------

    [Fact]
    public async Task Refused_changes_on_the_own_account_record_no_entry()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-self", systemAdmin: true);
        await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-self-keeper", systemAdmin: true);
        using var client = await SignInAsync(actor);

        var lockResponse = await client.PutAsJsonAsync($"{Users}/{actor.Id}/status", new { enabled = false });
        var demoteResponse = await client.PutAsJsonAsync($"{Users}/{actor.Id}/roles", new { systemAdmin = false });
        var deleteResponse = await client.DeleteAsync($"{Users}/{actor.Id}");

        lockResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        demoteResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await EntryCountByActorAsync(actor.Id)).Should().Be(0, "a refused change writes no entry");
    }

    [Fact]
    public async Task Deleting_a_user_who_owns_catalog_data_records_no_entry()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-owns", systemAdmin: true);
        var owner = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-owns-user");
        await SeedOwnedExternalServiceAsync(owner.Id);
        using var client = await SignInAsync(actor);

        var response = await client.DeleteAsync($"{Users}/{owner.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await EntryCountByActorAsync(actor.Id)).Should().Be(0, "a refused deletion writes no entry");
    }

    [Fact]
    public async Task Creating_or_editing_to_a_taken_name_records_no_entry()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-taken", systemAdmin: true);
        var taken = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-taken-name");
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-taken-user");
        using var client = await SignInAsync(actor);

        var duplicateCreate = await client.PostAsJsonAsync(Users, new
        {
            username = taken.Username,
            email = $"{AdminUserTestData.Unique("audit-taken-second")}@example.test",
            password = AdminUserTestData.Password,
        });
        var duplicateName = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = taken.Username, email = $"{AdminUserTestData.Unique("audit-taken-mail")}@example.test" });
        var duplicateEmail = await client.PutAsJsonAsync($"{Users}/{target.Id}",
            new { username = AdminUserTestData.Unique("audit-taken-new"), email = taken.Email });

        duplicateCreate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        duplicateName.StatusCode.Should().Be(HttpStatusCode.Conflict);
        duplicateEmail.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await EntryCountByActorAsync(actor.Id)).Should().Be(0, "a refused create or edit writes no entry");
    }

    [Fact]
    public async Task Changes_without_effect_record_no_entry()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-noop", systemAdmin: true);
        var locked = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-noop-locked", enabled: false);
        var admin = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-noop-admin", systemAdmin: true);
        var plain = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-noop-plain");
        using var client = await SignInAsync(actor);

        var alreadyLocked = await client.PutAsJsonAsync($"{Users}/{locked.Id}/status", new { enabled = false });
        var roleAlreadyHeld = await client.PutAsJsonAsync($"{Users}/{admin.Id}/roles", new { systemAdmin = true });
        var sameNameAndAddress = await client.PutAsJsonAsync($"{Users}/{plain.Id}",
            new { username = plain.Username, email = plain.Email });

        alreadyLocked.StatusCode.Should().Be(HttpStatusCode.NoContent);
        roleAlreadyHeld.StatusCode.Should().Be(HttpStatusCode.NoContent);
        sameNameAndAddress.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await EntryCountByActorAsync(actor.Id)).Should().Be(0, "a change without effect writes no entry");
    }

    // ---------------- one transaction ----------------

    [Fact]
    public async Task A_failed_audit_entry_write_rolls_back_a_lock()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-rollback-lock", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-rollback-lock-user");
        using var client = await SignInAsync(actor);

        await using (await RefuseAuditEntryWritesAsync())
        {
            var response = await client.PutAsJsonAsync($"{Users}/{target.Id}/status", new { enabled = false });
            ((int)response.StatusCode).Should().BeGreaterThanOrEqualTo(500,
                "the lock cannot be stored when its audit entry cannot be written");
        }

        (await AdminUserTestData.ReadAsync(factory.Services, target.Id))!.Enabled
            .Should().BeTrue("the change and its entry share one transaction");
        (await EntryCountByActorAsync(actor.Id)).Should().Be(0);
    }

    [Fact]
    public async Task A_failed_audit_entry_write_rolls_back_an_edit()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-rollback-edit", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-rollback-edit-user");
        using var client = await SignInAsync(actor);
        var newUsername = AdminUserTestData.Unique("audit-rollback-renamed");

        await using (await RefuseAuditEntryWritesAsync())
        {
            var response = await client.PutAsJsonAsync($"{Users}/{target.Id}",
                new { username = newUsername, email = $"{newUsername}@example.test" });
            ((int)response.StatusCode).Should().BeGreaterThanOrEqualTo(500,
                "the edit cannot be stored when its audit entry cannot be written");
        }

        var state = await AdminUserTestData.ReadAsync(factory.Services, target.Id);
        state!.Username.Should().Be(target.Username, "the change and its entry share one transaction");
        state.Email.Should().Be(target.Email, "the change and its entry share one transaction");
        (await EntryCountByActorAsync(actor.Id)).Should().Be(0);
    }

    [Fact]
    public async Task A_failed_audit_entry_write_rolls_back_a_delete()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-rollback-delete", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-rollback-delete-user");
        using var client = await SignInAsync(actor);

        await using (await RefuseAuditEntryWritesAsync())
        {
            var response = await client.DeleteAsync($"{Users}/{target.Id}");
            ((int)response.StatusCode).Should().BeGreaterThanOrEqualTo(500,
                "the deletion cannot be stored when its audit entry cannot be written");
        }

        (await AdminUserTestData.ReadAsync(factory.Services, target.Id))
            .Should().NotBeNull("the change and its entry share one transaction");
        (await EntryCountByActorAsync(actor.Id)).Should().Be(0);
    }

    // ---------------- names after a deletion ----------------

    [Fact]
    public async Task Entries_of_a_deleted_user_and_by_a_deleted_administrator_keep_their_names()
    {
        var first = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-gone-admin", systemAdmin: true);
        var second = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-live-admin", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-gone-user");

        using (var firstClient = await SignInAsync(first))
        {
            (await firstClient.PutAsJsonAsync($"{Users}/{target.Id}/status", new { enabled = false }))
                .StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await firstClient.DeleteAsync($"{Users}/{target.Id}"))
                .StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using var secondClient = await SignInAsync(second);
        (await secondClient.DeleteAsync($"{Users}/{first.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AdminUserTestData.ReadAsync(factory.Services, first.Id)).Should().BeNull();
        (await AdminUserTestData.ReadAsync(factory.Services, target.Id)).Should().BeNull();

        var byTargetName = await ReadAuditLogAsync(secondClient,
            $"?user={Uri.EscapeDataString(target.Username)}&max=100");
        byTargetName.Select(entry => (entry.Action, entry.ActorUsername, entry.TargetUsername)).Should().Equal(
            ("user_deleted", first.Username, target.Username),
            ("user_locked", first.Username, target.Username));

        var byDeletedAdminName = await ReadAuditLogAsync(secondClient,
            $"?user={Uri.EscapeDataString(first.Username)}&max=100");
        byDeletedAdminName.Select(entry => (entry.Action, entry.ActorUsername, entry.TargetUsername)).Should().Equal(
            ("user_deleted", second.Username, first.Username),
            ("user_deleted", first.Username, target.Username),
            ("user_locked", first.Username, target.Username));
    }

    // ---------------- listing: order, paging, filters ----------------

    [Fact]
    public async Task The_audit_log_lists_newest_first_and_pages_through_the_entries()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-page", systemAdmin: true);
        var firstTarget = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-page-one");
        var secondTarget = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-page-two");
        using var client = await SignInAsync(actor);

        (await client.PutAsJsonAsync($"{Users}/{firstTarget.Id}/status", new { enabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PutAsJsonAsync($"{Users}/{secondTarget.Id}/status", new { enabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PutAsJsonAsync($"{Users}/{firstTarget.Id}/status", new { enabled = true }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var mine = $"?user={Uri.EscapeDataString(actor.Username)}";

        var all = await ReadAuditLogAsync(client, $"{mine}&max=100");
        all.Select(entry => (entry.Action, entry.TargetUserId)).Should().Equal(
            ("user_unlocked", firstTarget.Id),
            ("user_locked", secondTarget.Id),
            ("user_locked", firstTarget.Id));
        all.Select(entry => entry.At).Should().BeInDescendingOrder();

        var defaults = await ReadAuditLogAsync(client, mine);
        defaults.Should().HaveCount(3, "the default page starts at 0 and holds 50 entries");

        var firstPage = await ReadAuditLogAsync(client, $"{mine}&first=0&max=2");
        firstPage.Select(entry => (entry.Action, entry.TargetUserId)).Should().Equal(
            ("user_unlocked", firstTarget.Id),
            ("user_locked", secondTarget.Id));

        var secondPage = await ReadAuditLogAsync(client, $"{mine}&first=2&max=2");
        secondPage.Should().ContainSingle().Which.TargetUserId.Should().Be(firstTarget.Id);

        var beyondTheEnd = await ReadAuditLogAsync(client, $"{mine}&first=5&max=2");
        beyondTheEnd.Should().BeEmpty();
    }

    [Fact]
    public async Task The_action_filter_returns_only_that_action()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-filter", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-filter-user");
        using var client = await SignInAsync(actor);

        (await client.PutAsJsonAsync($"{Users}/{target.Id}/status", new { enabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PutAsJsonAsync($"{Users}/{target.Id}/status", new { enabled = true }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var mine = $"?user={Uri.EscapeDataString(actor.Username)}";
        var locked = await ReadAuditLogAsync(client, $"{mine}&action=user_locked");
        locked.Should().ContainSingle().Which.Action.Should().Be("user_locked");
        var unlocked = await ReadAuditLogAsync(client, $"{mine}&action=user_unlocked");
        unlocked.Should().ContainSingle().Which.Action.Should().Be("user_unlocked");
    }

    [Fact]
    public async Task The_user_filter_matches_either_name_case_insensitively_and_treats_wildcards_literally()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-wildcard", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var literal = await CreateNamedAccountAsync($"wild_{suffix}");
        var decoy = await CreateNamedAccountAsync($"wildA{suffix}");
        using var client = await SignInAsync(actor);

        (await client.PutAsJsonAsync($"{Users}/{literal.Id}/status", new { enabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PutAsJsonAsync($"{Users}/{decoy.Id}/status", new { enabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var byActor = await ReadAuditLogAsync(client, $"?user={Uri.EscapeDataString(actor.Username)}&max=100");
        byActor.Select(entry => entry.TargetUserId).Should().BeEquivalentTo(new[] { literal.Id, decoy.Id });

        var byActorUpper = await ReadAuditLogAsync(client,
            $"?user={Uri.EscapeDataString(actor.Username.ToUpperInvariant())}&max=100");
        byActorUpper.Select(entry => entry.TargetUserId).Should().BeEquivalentTo(new[] { literal.Id, decoy.Id },
            "the filter ignores case");

        var byLiteralUnderscore = await ReadAuditLogAsync(client, $"?user=wild_{suffix}&max=100");
        byLiteralUnderscore.Should().ContainSingle(
            "an underscore is an ordinary character, not a single-character wildcard")
            .Which.TargetUsername.Should().Be(literal.Username);

        var byTargetUpper = await ReadAuditLogAsync(client,
            $"?user={Uri.EscapeDataString(literal.Username.ToUpperInvariant())}&max=100");
        byTargetUpper.Should().ContainSingle().Which.TargetUserId.Should().Be(literal.Id);

        var percentIsOrdinary = await ReadAuditLogAsync(client, "?user=%25&max=100");
        percentIsOrdinary.Should().BeEmpty("a percent sign is an ordinary character, not a wildcard");
    }

    [Fact]
    public async Task Bad_filter_values_answer_400()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-bad-query", systemAdmin: true);
        using var client = await SignInAsync(actor);

        foreach (var query in new[] { "?action=user_exploded", "?max=0", "?max=101", "?first=-1" })
        {
            var response = await client.GetAsync($"{AuditLog}{query}");
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"'{query}' is not a valid audit-log query");
        }

        (await client.GetAsync($"{AuditLog}?max=100")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"{AuditLog}?first=0&max=1&action=user_locked")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_user_without_the_role_gets_403_and_a_request_without_a_token_401()
    {
        using var anonymous = factory.CreateHttpsClient();
        var anonymousResponse = await anonymous.GetAsync(AuditLog);
        anonymousResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var normal = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-no-role");
        using var client = await SignInAsync(normal);
        var forbiddenResponse = await client.GetAsync(AuditLog);
        forbiddenResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Write_verbs_on_the_audit_log_route_change_nothing()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-readonly", systemAdmin: true);
        var target = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-readonly-user");
        using var client = await SignInAsync(actor);
        (await client.PutAsJsonAsync($"{Users}/{target.Id}/status", new { enabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var before = await StoredRowTextsAsync();
        before.Should().NotBeEmpty();

        var post = await client.PostAsJsonAsync(AuditLog, new { action = "user_locked" });
        var put = await client.PutAsJsonAsync(AuditLog, new { action = "user_locked" });
        var patch = await client.PatchAsJsonAsync(AuditLog, new { action = "user_locked" });
        var delete = await client.DeleteAsync(AuditLog);

        new[] { post, put, patch, delete }.Should().OnlyContain(response => !response.IsSuccessStatusCode);
        (await StoredRowTextsAsync()).Should().Equal(before,
            "no write verb on the route may add, change or remove an entry");
    }

    // ---------------- no secret stored ----------------

    [Fact]
    public async Task Stored_entries_contain_neither_the_password_nor_the_email_address()
    {
        var actor = await AdminUserTestData.CreateAccountAsync(factory.Services, "audit-secret", systemAdmin: true);
        using var client = await SignInAsync(actor);
        var username = AdminUserTestData.Unique("audit-secret-user");
        var email = $"{username}@example.test";

        var createResponse = await client.PostAsJsonAsync(Users, new
        {
            username,
            email,
            password = AdminUserTestData.Password,
        });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await AdminUserTestData.ReadByNameAsync(factory.Services, username);

        var newUsername = AdminUserTestData.Unique("audit-secret-renamed");
        var newEmail = $"{newUsername}@example.test";
        (await client.PutAsJsonAsync($"{Users}/{created!.Id}", new { username = newUsername, email = newEmail }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PutAsJsonAsync($"{Users}/{created.Id}/status", new { enabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"{Users}/{created.Id}"))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rows = await StoredRowTextsAsync();
        rows.Should().NotBeEmpty();
        rows.Should().NotContain(row => row.Contains(AdminUserTestData.Password, StringComparison.OrdinalIgnoreCase),
            "no stored entry may carry a password");
        rows.Should().NotContain(row => row.Contains(email, StringComparison.OrdinalIgnoreCase),
            "no stored entry may carry an email address");
        rows.Should().NotContain(row => row.Contains(newEmail, StringComparison.OrdinalIgnoreCase),
            "an edited address is recorded as changed, never stored");
    }

    // ---------------- helpers ----------------

    private static Dictionary<string, string?> GrantDetails(string grantee, string permission) => new()
    {
        ["label"] = "tier:gold",
        ["grantee"] = grantee,
        ["permission"] = permission,
    };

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

    private async Task<TestAccount> CreateNamedAccountAsync(string username, bool systemAdmin = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (systemAdmin && !await roles.RoleExistsAsync(AdminUserTestData.SystemAdminRole))
            await roles.CreateAsync(new IdentityRole(AdminUserTestData.SystemAdminRole));

        var user = new AppUser
        {
            Id = Guid.NewGuid().ToString(),
            UserName = username,
            Email = $"{username}@example.test",
            EmailConfirmed = true,
        };
        var created = await users.CreateAsync(user, AdminUserTestData.Password);
        created.Succeeded.Should().BeTrue(string.Join("; ", created.Errors.Select(error => error.Description)));
        if (systemAdmin)
        {
            var granted = await users.AddToRoleAsync(user, AdminUserTestData.SystemAdminRole);
            granted.Succeeded.Should().BeTrue(string.Join("; ", granted.Errors.Select(error => error.Description)));
        }
        return new TestAccount(user.Id, username, user.Email);
    }

    private async Task<Label> SeedLabelAsync(TestAccount owner, string key, string value)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var label = new Label
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner.Id,
            Key = key,
            Value = value,
            Kind = LabelKinds.Business,
            IsProtected = false,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        database.Labels.Add(label);
        await database.SaveChangesAsync();
        return label;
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

    private Task<List<AuditEntryView>> AuditLogForAsync(HttpClient client, TestAccount account) =>
        ReadAuditLogAsync(client, $"?user={Uri.EscapeDataString(account.Username)}&max=100");

    private static async Task<List<AuditEntryView>> ReadAuditLogAsync(HttpClient client, string query)
    {
        var response = await client.GetAsync($"{AuditLog}{query}");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the audit log answers an administrator: {0}", body);
        return ParseEntries(body);
    }

    private static List<AuditEntryView> ParseEntries(string json)
    {
        using var document = JsonDocument.Parse(json);
        document.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
        return document.RootElement.EnumerateArray().Select(ToEntry).ToList();
    }

    private static AuditEntryView ToEntry(JsonElement element)
    {
        var id = element.GetProperty("id");
        var details = element.TryGetProperty("details", out var rawDetails) && rawDetails.ValueKind == JsonValueKind.Object
            ? rawDetails.EnumerateObject().ToDictionary(
                property => property.Name,
                property => property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.GetString())
            : null;

        return new AuditEntryView(
            id.ValueKind == JsonValueKind.String ? id.GetString()! : id.GetRawText(),
            DateTimeOffset.Parse(element.GetProperty("at").GetString()!, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind),
            StringOf(element, "actorUserId"),
            StringOf(element, "actorUsername"),
            StringOf(element, "action"),
            StringOf(element, "targetUserId"),
            StringOf(element, "targetUsername"),
            details);
    }

    private static string StringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : string.Empty;

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement;
    }

    // ---------------- raw store access ----------------

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(TestDatabase.RequireConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(TestDatabase.RequireConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static Task<long> EntryCountByActorAsync(string actorUserId) =>
        ScalarAsync("SELECT count(*) FROM admin_audit_entries WHERE actor_user_id = @actor", ("actor", actorUserId));

    private static async Task<List<string>> StoredRowTextsAsync()
    {
        var texts = new List<string>();
        await using var connection = new NpgsqlConnection(TestDatabase.RequireConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT concat_ws(' | ', id::text, actor_user_id, actor_username, action, " +
            "coalesce(target_user_id, ''), coalesce(target_username, ''), coalesce(details::text, '')) " +
            "FROM admin_audit_entries";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) texts.Add(reader.GetString(0));
        return texts;
    }

    private const string RefusalFunction = "auditnode_test_refuse_audit_entry";

    /// <summary>
    /// Makes every insert into the audit table fail while the returned scope is open, so a test can
    /// ask whether the change and its entry are stored together or not at all.
    /// </summary>
    private static async Task<RefusingAuditWrites> RefuseAuditEntryWritesAsync()
    {
        await ExecuteAsync($"""
            CREATE OR REPLACE FUNCTION {RefusalFunction}() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'audit entry write refused for the test';
            END;
            $fn$;
            DROP TRIGGER IF EXISTS {RefusalFunction} ON admin_audit_entries;
            CREATE TRIGGER {RefusalFunction} BEFORE INSERT ON admin_audit_entries
            FOR EACH ROW EXECUTE FUNCTION {RefusalFunction}();
            """);
        return new RefusingAuditWrites();
    }

    private sealed class RefusingAuditWrites : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await ExecuteAsync($"""
            DROP TRIGGER IF EXISTS {RefusalFunction} ON admin_audit_entries;
            DROP FUNCTION IF EXISTS {RefusalFunction}();
            """);
    }

    private sealed record AuditEntryView(
        string Id,
        DateTimeOffset At,
        string ActorUserId,
        string ActorUsername,
        string Action,
        string TargetUserId,
        string TargetUsername,
        Dictionary<string, string?>? Details);
}
