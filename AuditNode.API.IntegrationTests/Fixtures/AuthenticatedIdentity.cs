using AuditNode.Application.Interfaces;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Fixtures;

/// <summary>
/// Mints access tokens the API will actually accept.
///
/// Since the API validates every token against the database — the account must exist and be
/// enabled, the security stamp must match, and the session must still have a live refresh
/// token — a hand-rolled JWT with a made-up subject is rejected no matter how well it is
/// signed. These helpers create the real rows so tests exercise the same path a browser does,
/// without adding a test-only bypass to production code.
/// </summary>
public static class AuthenticatedIdentity
{
    /// <summary>
    /// Creates (or reuses) an account with the given subject id, gives it a live session, and
    /// returns a bearer token bound to that session. Roles ride on the claims, but the
    /// authorization policy re-reads them from the store, so a role is also granted in the DB.
    /// </summary>
    public static async Task<string> CreateTokenAsync(
        this AuditNodeWebApplicationFactory factory,
        string subject,
        bool systemAdmin = false,
        string password = "Integration!Pass1")
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var tokens = scope.ServiceProvider.GetRequiredService<IIdentityTokenIssuer>();
        var store = scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>();

        // The role only exists after somebody registered or the seeder ran. A test identity is
        // created directly, so the role has to be ensured here or AddToRoleAsync silently fails
        // and the caller ends up unprivileged while still holding an admin-looking token.
        if (!await roleManager.RoleExistsAsync("SystemAdmin"))
            await roleManager.CreateAsync(new IdentityRole("SystemAdmin"));

        var user = await users.FindByIdAsync(subject);
        if (user is null)
        {
            user = new AppUser
            {
                Id = subject,
                UserName = subject,
                Email = $"{subject}@auditnode.test",
                EmailConfirmed = true,
            };
            var created = await users.CreateAsync(user, password);
            if (!created.Succeeded)
                throw new InvalidOperationException(
                    $"Could not create test identity '{subject}': " +
                    string.Join("; ", created.Errors.Select(error => error.Code)));
        }

        // Clear both kinds of block so a previous test cannot leak into this one: the
        // administrative flag and the failed-attempt counter.
        user.IsDisabled = false;
        user.LockoutEnd = null;
        user.AccessFailedCount = 0;
        if (string.IsNullOrEmpty(user.SecurityStamp)) await users.UpdateSecurityStampAsync(user);
        else await users.UpdateAsync(user);

        if (systemAdmin && !await users.IsInRoleAsync(user, "SystemAdmin"))
        {
            var granted = await users.AddToRoleAsync(user, "SystemAdmin");
            if (!granted.Succeeded)
                throw new InvalidOperationException(
                    $"Could not grant SystemAdmin to '{subject}': " +
                    string.Join("; ", granted.Errors.Select(error => error.Code)));
        }
        if (!systemAdmin && await users.IsInRoleAsync(user, "SystemAdmin"))
            await users.RemoveFromRoleAsync(user, "SystemAdmin");

        var refresh = await store.CreateAsync(user.Id, familyId: null);
        var access = tokens.CreateAccessToken(
            user.Id,
            user.UserName ?? subject,
            user.Email,
            systemAdmin ? ["SystemAdmin"] : [],
            refresh.FamilyId,
            user.SecurityStamp ?? string.Empty);

        return access.Token;
    }

    /// <summary>Removes the account its refresh tokens, so a test cannot leak state forward.</summary>
    public static async Task RemoveIdentityAsync(this AuditNodeWebApplicationFactory factory, string subject)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var context = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

        var user = await users.FindByIdAsync(subject);
        if (user is not null) await users.DeleteAsync(user);
        await context.SaveChangesAsync();
    }

    /// <summary>Disables the account the way the admin endpoint does: the flag and the stamp move together.</summary>
    public static async Task SetLockedOutAsync(this AuditNodeWebApplicationFactory factory, string subject)
    {
        await factory.UpdateUserAsync(subject, user =>
        {
            user.IsDisabled = true;
            return true;
        }, rotateStamp: true);
    }

    /// <summary>
    /// Sets LockoutEnd exactly as Identity does after too many wrong passwords: the account-level
    /// throttle, not the administrative flag. Kept separate so a test can prove the two are not
    /// treated the same.
    /// </summary>
    public static Task SetLockoutEndAsync(
        this AuditNodeWebApplicationFactory factory, string subject, DateTimeOffset until) =>
        factory.UpdateUserAsync(subject, user =>
        {
            user.LockoutEnd = until;
            user.LockoutEnabled = true;
            return true;
        });

    private static async Task UpdateUserAsync(
        this AuditNodeWebApplicationFactory factory,
        string subject,
        Func<AppUser, bool> change,
        bool rotateStamp = false)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        var user = await users.FindByIdAsync(subject)
            ?? throw new InvalidOperationException($"No identity '{subject}'.");

        if (!change(user)) return;
        if (rotateStamp) await users.UpdateSecurityStampAsync(user);
        else await users.UpdateAsync(user);
    }

    /// <summary>Rotates the stamp, which is how a forced sign-out is expressed.</summary>
    public static async Task RotateSecurityStampAsync(this AuditNodeWebApplicationFactory factory, string subject)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        var user = await users.FindByIdAsync(subject)
            ?? throw new InvalidOperationException($"No identity '{subject}'.");
        var rotated = await users.UpdateSecurityStampAsync(user);
        if (!rotated.Succeeded)
            throw new InvalidOperationException("Could not rotate the security stamp.");
    }

    /// <summary>Grants or revokes SystemAdmin and rotates the stamp, matching the admin endpoint.</summary>
    public static async Task SetSystemAdminAsync(
        this AuditNodeWebApplicationFactory factory, string subject, bool systemAdmin)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

        if (!await roleManager.RoleExistsAsync("SystemAdmin"))
            await roleManager.CreateAsync(new IdentityRole("SystemAdmin"));

        var user = await users.FindByIdAsync(subject)
            ?? throw new InvalidOperationException($"No identity '{subject}'.");

        var held = await users.IsInRoleAsync(user, "SystemAdmin");
        if (systemAdmin && !held) await users.AddToRoleAsync(user, "SystemAdmin");
        if (!systemAdmin && held) await users.RemoveFromRoleAsync(user, "SystemAdmin");

        await users.UpdateSecurityStampAsync(user);
    }

    /// <summary>
    /// Starts a new sign-in session for an existing (or new) account and returns both tokens.
    /// Two calls produce two independent families, which is how multiple devices are modelled.
    /// </summary>
    public static async Task<TestSession> CreateSessionAsync(
        this AuditNodeWebApplicationFactory factory, string subject)
    {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var tokens = scope.ServiceProvider.GetRequiredService<IIdentityTokenIssuer>();
        var store = scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>();

        var user = await users.FindByIdAsync(subject);
        if (user is null)
        {
            user = new AppUser
            {
                Id = subject,
                UserName = subject,
                Email = $"{subject}@auditnode.test",
                EmailConfirmed = true,
            };
            var created = await users.CreateAsync(user, "Integration!Pass1");
            if (!created.Succeeded)
                throw new InvalidOperationException(
                    $"Could not create test identity '{subject}': " +
                    string.Join("; ", created.Errors.Select(error => error.Code)));
            await users.UpdateSecurityStampAsync(user);
        }

        var roles = await users.GetRolesAsync(user);
        var refresh = await store.CreateAsync(user.Id, familyId: null);
        var access = tokens.CreateAccessToken(
            user.Id, user.UserName ?? subject, user.Email, roles,
            refresh.FamilyId, user.SecurityStamp ?? string.Empty);

        return new TestSession(access.Token, refresh.Token, refresh.FamilyId);
    }

    /// <summary>Revokes one session, standing in for a sign-out on that device.</summary>
    public static async Task RevokeFamilyAsync(this AuditNodeWebApplicationFactory factory, Guid familyId)
    {
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>();
        await store.RevokeFamilyAsync(familyId);
    }
}

/// <summary>One sign-in: the bearer token, the opaque refresh token, and its session id.</summary>
public sealed record TestSession(string AccessToken, string RefreshToken, Guid FamilyId);
