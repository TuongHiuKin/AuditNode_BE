using AuditNode.Application.DTOs;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Identity;
using AuditNode.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AuditNode.Infrastructure.Identity;

/// <summary>
/// Creates the very first SystemAdmin. Without it a fresh database has no way in: registration
/// only creates plain users, and only an administrator can grant roles.
///
/// Credentials come from <c>Identity:BootstrapAdmin:Username/Email/Password</c>. When those
/// settings are absent the seeder is a no-op, so ordinary deployments are unaffected.
///
/// Two rules keep this from becoming a privilege-escalation path:
/// <list type="number">
/// <item>If any SystemAdmin already exists, nothing happens. The bootstrap account is a
/// first-run convenience, not a permanent back door.</item>
/// <item>If the configured username belongs to an existing account that is not an administrator,
/// startup fails. Silently promoting a user because their name matched a configuration value
/// would hand administrative rights to whoever registered that name first.</item>
/// </list>
/// </summary>
public static class IdentitySeeder
{
    public const string UsernameKey = "Identity:BootstrapAdmin:Username";
    public const string EmailKey = "Identity:BootstrapAdmin:Email";
    public const string PasswordKey = "Identity:BootstrapAdmin:Password";

    /// <summary>Arbitrary constant; the only requirement is that every instance uses the same one.</summary>
    private const long AdvisoryLockKey = 918273645;

    public static async Task SeedAsync(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var username = configuration[UsernameKey];
        var password = configuration[PasswordKey];
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return;

        var users = services.GetRequiredService<UserManager<AppUser>>();
        var roles = services.GetRequiredService<RoleManager<IdentityRole>>();
        var database = services.GetRequiredService<AuditDbContext>();

        // One transaction, and a transaction-scoped advisory lock inside it. The lock is released
        // by PostgreSQL when the transaction ends, so a crash cannot leave it held — which the
        // session-scoped variant would, because the connection is not pinned between statements.
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.Database.ExecuteSqlRawAsync(
            $"SELECT pg_advisory_xact_lock({AdvisoryLockKey})", cancellationToken);

        try
        {
            if (await HasAnySystemAdminAsync(users, cancellationToken))
            {
                logger.LogDebug("An administrator already exists; the bootstrap identity is not needed.");
                await transaction.CommitAsync(cancellationToken);
                return;
            }

            if (!await roles.RoleExistsAsync(IdentityAuthService.SystemAdminRole))
                await roles.CreateAsync(new IdentityRole(IdentityAuthService.SystemAdminRole));

            var existing = await users.FindByNameAsync(username);
            if (existing is not null)
            {
                // The name is taken but there is no administrator. Promoting this account would
                // grant admin rights to whoever created it — refuse and say exactly what to do.
                throw new IdentityConfigurationException(
                    $"Bootstrap administrator username '{username}' is already taken by an account " +
                    "that is not a SystemAdmin. Refusing to escalate it. Remove that account, or " +
                    "configure Identity:BootstrapAdmin:Username with a free name.");
            }

            var user = new AppUser
            {
                UserName = username,
                Email = configuration[EmailKey],
                EmailConfirmed = true,
            };

            var created = await users.CreateAsync(user, password);
            if (!created.Succeeded)
            {
                throw new IdentityConfigurationException(
                    $"Bootstrap administrator '{username}' could not be created: " +
                    string.Join("; ", created.Errors.Select(error => error.Description)));
            }

            var granted = await users.AddToRoleAsync(user, IdentityAuthService.SystemAdminRole);
            if (!granted.Succeeded)
            {
                throw new IdentityConfigurationException(
                    $"Bootstrap administrator '{username}' could not be granted " +
                    $"{IdentityAuthService.SystemAdminRole}: " +
                    string.Join("; ", granted.Errors.Select(error => error.Description)));
            }

            await transaction.CommitAsync(cancellationToken);
            logger.LogInformation("Bootstrap administrator {Username} created.", username);
        }
        catch
        {
            // Single rollback site. Rolling back on each failure path as well would attempt to
            // close an already-finished transaction and mask the real error. A succeeded flag
            // also keeps commit-then-throw paths (none today) from rolling back nothing.
            try { await transaction.RollbackAsync(CancellationToken.None); }
            catch (InvalidOperationException) { /* transaction already completed */ }
            throw;
        }
    }

    /// <summary>
    /// True when at least one account already holds the role. Counting through the role store
    /// rather than the users table means a manually granted administrator is recognised too.
    /// </summary>
    private static async Task<bool> HasAnySystemAdminAsync(
        UserManager<AppUser> users, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var admins = await users.GetUsersInRoleAsync(IdentityAuthService.SystemAdminRole);
        return admins.Count > 0;
    }
}
