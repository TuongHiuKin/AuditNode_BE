using AuditNode.Infrastructure.Identity;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Admin;

internal sealed record TestAccount(string Id, string Username, string Email);

internal sealed record AccountState(
    string Id,
    string Username,
    string? Email,
    bool EmailConfirmed,
    bool Enabled,
    bool IsSystemAdmin);

/// <summary>
/// Creates accounts and reads them back from the store. Accounts are test input; what the tests
/// assert about a rule goes through the API or the service, never through these helpers.
/// </summary>
internal static class AdminUserTestData
{
    public const string Password = "Sup3rSecret!pass";
    public const string SystemAdminRole = "SystemAdmin";

    public static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 12)];

    public static async Task<TestAccount> CreateAccountAsync(
        IServiceProvider services, string prefix, bool systemAdmin = false, bool enabled = true)
    {
        var username = Unique(prefix);
        var email = $"{username}@example.test";
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

        if (systemAdmin && !await roles.RoleExistsAsync(SystemAdminRole))
            await roles.CreateAsync(new IdentityRole(SystemAdminRole));

        var user = new AppUser
        {
            Id = Guid.NewGuid().ToString(),
            UserName = username,
            Email = email,
            EmailConfirmed = true,
            IsDisabled = !enabled,
        };
        var created = await users.CreateAsync(user, Password);
        created.Succeeded.Should().BeTrue(string.Join("; ", created.Errors.Select(error => error.Description)));

        if (systemAdmin)
        {
            var granted = await users.AddToRoleAsync(user, SystemAdminRole);
            granted.Succeeded.Should().BeTrue(string.Join("; ", granted.Errors.Select(error => error.Description)));
        }

        return new TestAccount(user.Id, username, email);
    }

    public static Task<AccountState?> ReadAsync(IServiceProvider services, string userId) =>
        ReadAsync(services, users => users.FindByIdAsync(userId));

    public static Task<AccountState?> ReadByNameAsync(IServiceProvider services, string username) =>
        ReadAsync(services, users => users.FindByNameAsync(username));

    public static Task<AccountState?> ReadByEmailAsync(IServiceProvider services, string email) =>
        ReadAsync(services, users => users.FindByEmailAsync(email));

    private static async Task<AccountState?> ReadAsync(
        IServiceProvider services, Func<UserManager<AppUser>, Task<AppUser?>> lookup)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = await lookup(users);
        if (user is null) return null;

        return new AccountState(
            user.Id,
            user.UserName ?? string.Empty,
            user.Email,
            user.EmailConfirmed,
            !user.IsDisabled,
            await users.IsInRoleAsync(user, SystemAdminRole));
    }
}
