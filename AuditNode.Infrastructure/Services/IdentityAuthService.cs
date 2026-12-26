using System.Security.Claims;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Identity;
using AuditNode.Infrastructure.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AuditNode.Infrastructure.Services;

/// <summary>
/// Local identity implementation. The application runs with nothing but PostgreSQL:
/// no external identity provider is involved.
///
/// Access tokens are self-signed JWTs; refresh tokens are opaque values persisted
/// as hashes and rotated on every refresh.
/// </summary>
public sealed class IdentityAuthService(
    UserManager<AppUser> users,
    RoleManager<IdentityRole> roles,
    IIdentityTokenIssuer tokens,
    IRefreshTokenStore refreshTokens,
    ISystemAdminMutationLock systemAdminLock,
    SignInThrottle throttle,
    AuditNode.Infrastructure.Data.AuditDbContext dbContext,
    ICurrentUserService currentUser,
    TimeProvider? timeProvider = null) : IIdentityAuthService, IIdentityAdminService
{
    public const string SystemAdminRole = "SystemAdmin";

    /// <summary>
    /// A fixed hash of a value nobody uses, so an unknown username costs the same hashing work as
    /// a known one. Without it the response time alone tells an attacker which usernames exist.
    /// Generated once at start-up; never matched, because no request supplies this password.
    /// </summary>
    private static readonly string DecoyHash =
        new PasswordHasher<AppUser>().HashPassword(new AppUser(), Guid.NewGuid().ToString());

    public async Task<IdentityTokenSet> LoginAsync(
        LoginRequestDto request,
        string? clientAddress = null,
        CancellationToken cancellationToken = default)
    {
        // Refused before the password is hashed: a throttled pair must not cost the server work.
        if (throttle.RetryAfter(clientAddress, request.Username) is { } retryAfter)
            throw new IdentityThrottledException(retryAfter);

        var user = await users.FindByNameAsync(request.Username);

        if (user is null)
        {
            // Spend the same time as a real verification, then fail with the same exception.
            _ = new PasswordHasher<AppUser>().VerifyHashedPassword(new AppUser(), DecoyHash, request.Password);
            RegisterFailure(clientAddress, request.Username);
            throw new IdentityAuthenticationException();
        }

        if (!IsEnabled(user))
        {
            RegisterFailure(clientAddress, request.Username);
            throw new IdentityAuthenticationException();
        }

        if (!await users.CheckPasswordAsync(user, request.Password))
        {
            // No AccessFailedAsync here. With account lockout off it would only write a column
            // nothing reads, and the per-(address, username) budget below is what actually limits
            // guessing — one that an attacker cannot spend on somebody else's behalf.
            RegisterFailure(clientAddress, request.Username);
            throw new IdentityAuthenticationException();
        }

        throttle.RegisterSuccess(clientAddress, request.Username);
        return await IssueAsync(user, cancellationToken);
    }

    private void RegisterFailure(string? clientAddress, string username)
    {
        // The failure is already recorded; a non-null delay only decides what the response says.
        // Throwing here would surface the refusal as the cause of the sign-in failing, which it is
        // not — the password was wrong.
        _ = throttle.RegisterFailure(clientAddress, username);
    }

    public async Task RegisterAsync(RegisterRequestDto request, CancellationToken cancellationToken = default)
    {
        if (!await roles.RoleExistsAsync(SystemAdminRole))
            await roles.CreateAsync(new IdentityRole(SystemAdminRole));

        var user = new AppUser
        {
            UserName = request.Username,
            Email = request.Email,
            EmailConfirmed = true,
        };

        var created = await users.CreateAsync(user, request.Password);
        if (created.Succeeded) return;

        if (created.Errors.Any(error => error.Code.StartsWith("Duplicate", StringComparison.Ordinal)))
            throw new IdentityConflictException(IdentityConflictReason.IdentityExists);

        // Identity rejected the data itself (weak password, invalid characters). Reporting this as
        // an authentication failure would tell the caller "wrong credentials" about a request that
        // had no credentials to be wrong — and would hide which field needs fixing.
        throw new IdentityValidationException(GroupByIdentityError(created.Errors));
    }

    public async Task<IdentityTokenSet> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var stored = await refreshTokens.FindActiveAsync(refreshToken, cancellationToken);
        if (stored is null)
        {
            // The token is not active. Either it never existed, or it was rotated already — and
            // the second case is a replay: whoever holds a spent token is not the client that
            // rotated it. Find the row to tell those apart, and end the whole session on a replay.
            var spent = await refreshTokens.FindByTokenAsync(refreshToken, cancellationToken);
            if (spent is not null && await refreshTokens.IsReplayedAsync(spent, cancellationToken))
            {
                await refreshTokens.RevokeFamilyAsync(spent.FamilyId, cancellationToken);
                // Commit before throwing: a rolled-back revocation would leave the stolen token
                // family alive, which is exactly what this branch exists to prevent.
            }

            throw new IdentityAuthenticationException();
        }

        var user = await users.FindByIdAsync(stored.UserId);
        if (user is null || !IsEnabled(user))
            throw new IdentityAuthenticationException();

        // Rotate inside one transaction. RevokeAsync reports whether this caller won the race:
        // when it returns false the token was already rotated or revoked by someone else, so the
        // request must not mint a second successor.
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var revoked = await refreshTokens.RevokeAsync(stored, cancellationToken);
        if (!revoked)
        {
            // A token that reached here was active a moment ago, so losing the race means it was
            // rotated concurrently. Treat it as a replay and take the whole session down.
            await refreshTokens.RevokeFamilyAsync(stored.FamilyId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new IdentityAuthenticationException();
        }

        var issued = await refreshTokens.CreateAsync(stored.UserId, stored.FamilyId, cancellationToken);
        await refreshTokens.MarkReplacedAsync(stored.Id, HashOf(issued.Token), cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var access = await IssueAccessAsync(user, issued.FamilyId, cancellationToken);
        return new IdentityTokenSet(access.Token, issued.Token, access.ExpiresIn, issued.ExpiresIn);
    }

    public async Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var stored = await refreshTokens.FindActiveAsync(refreshToken, cancellationToken);
        // Revoke the whole family: signing out ends this device's session, and every token
        // descended from the same sign-in must die with it. Other devices keep their own family.
        if (stored is not null)
            await refreshTokens.RevokeFamilyAsync(stored.FamilyId, cancellationToken);
    }

    public CurrentUserDto GetCurrentUser(ClaimsPrincipal principal) => new()
    {
        Id = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty,
        Username = principal.FindFirstValue(ClaimTypes.Name) ?? string.Empty,
        Email = principal.FindFirstValue(ClaimTypes.Email),
        Roles = principal.FindAll(ClaimTypes.Role).Select(claim => claim.Value).Distinct().ToArray(),
    };

    private async Task<IdentityTokenSet> IssueAsync(AppUser user, CancellationToken cancellationToken)
    {
        // A fresh login starts a new family. Rotation reuses the family, which is what keeps one
        // device's session separable from another's.
        var refresh = await refreshTokens.CreateAsync(user.Id, familyId: null, cancellationToken);
        var access = await IssueAccessAsync(user, refresh.FamilyId, cancellationToken);
        return new IdentityTokenSet(access.Token, refresh.Token, access.ExpiresIn, refresh.ExpiresIn);
    }

    private async Task<AccessTokenIssue> IssueAccessAsync(AppUser user, Guid sessionId, CancellationToken cancellationToken)
    {
        var userRoles = await users.GetRolesAsync(user);
        // The stamp may be null for rows created before Identity assigned one; an empty string
        // keeps the claim present so the validator can compare it instead of treating the token
        // as unbound.
        var stamp = user.SecurityStamp ?? string.Empty;
        return tokens.CreateAccessToken(
            user.Id, user.UserName ?? string.Empty, user.Email, userRoles, sessionId, stamp);
    }

    private static string HashOf(string token) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))
            .ToLowerInvariant();

    // ---------------- administration ----------------

    /// <summary>
    /// Exact, case-insensitive lookup by username or email.
    ///
    /// The normalised columns are what Identity itself compares on sign-in, so "Alice" and "alice"
    /// resolve to the same row here without depending on a database collation — PostgreSQL's
    /// Contains is case-sensitive, which is why the previous version could not find "alice" from
    /// "Alice" even though it looked like it did.
    /// </summary>
    public async Task<IReadOnlyList<IdentityAdminUserDto>> FindUsersByExactIdentityAsync(
        string identifier, CancellationToken cancellationToken = default)
    {
        var needle = identifier.Trim();
        if (needle.Length == 0) return [];

        var normalizedName = users.NormalizeName(needle);
        var normalizedEmail = users.NormalizeEmail(needle);

        var matches = await users.Users
            .Where(user =>
                user.NormalizedUserName == normalizedName ||
                (user.NormalizedEmail != null && user.NormalizedEmail == normalizedEmail))
            .OrderBy(user => user.UserName)
            .Take(2)
            .ToListAsync(cancellationToken);

        var result = new List<IdentityAdminUserDto>(matches.Count);
        foreach (var user in matches)
        {
            result.Add(new IdentityAdminUserDto(
                user.Id,
                user.UserName ?? string.Empty,
                user.Email,
                IsEnabled(user),
                await users.IsInRoleAsync(user, SystemAdminRole)));
        }
        return result;
    }

    public async Task<IReadOnlyList<IdentityAdminUserDto>> ListUsersAsync(
        string? search, int first, int max, CancellationToken cancellationToken = default)
    {
        IQueryable<AppUser> query = users.Users;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var needle = search.Trim();
            query = query.Where(user =>
                user.UserName!.Contains(needle) || (user.Email != null && user.Email.Contains(needle)));
        }

        var page = query.OrderBy(user => user.UserName).Skip(first).Take(max).ToList();
        var result = new List<IdentityAdminUserDto>(page.Count);
        foreach (var user in page)
        {
            result.Add(new IdentityAdminUserDto(
                user.Id,
                user.UserName ?? string.Empty,
                user.Email,
                IsEnabled(user),
                await users.IsInRoleAsync(user, SystemAdminRole)));
        }
        return result;
    }

    public Task SetEnabledAsync(string userId, bool enabled, CancellationToken cancellationToken = default) =>
        systemAdminLock.ExecuteAsync(async _ =>
        {
            var user = await users.FindByIdAsync(userId) ?? throw new IdentityAuthenticationException();
            var wasDisabled = user.IsDisabled;

            if (!enabled)
            {
                RefuseSelfAction(userId);
                await EnsureRemainingEnabledAdminAsync(user);
            }

            // A dedicated column, not LockoutEnd: the framework writes LockoutEnd when it
            // throttles failed attempts, so storing "disabled" there made the two states
            // indistinguishable and let one overwrite the other.
            user.IsDisabled = !enabled;
            if (enabled) user.AccessFailedCount = 0;

            // Rotate the stamp so every access token issued before this call fails validation,
            // then drop the refresh tokens so the session cannot be renewed either. Both happen
            // under systemAdminLock, which is the transaction that keeps the last-admin
            // invariant true while it all commits.
            await users.UpdateSecurityStampAsync(user);

            var updated = await users.UpdateAsync(user);
            if (!updated.Succeeded)
                throw new IdentityInvariantViolationException();

            await refreshTokens.RevokeAllForUserAsync(user.Id, cancellationToken);

            // An account already in the wanted state keeps the effect above but records nothing:
            // only a change leaves an entry.
            if (wasDisabled != !enabled)
            {
                await RecordAsync(
                    enabled ? AdminAuditActions.UserUnlocked : AdminAuditActions.UserLocked,
                    user.Id,
                    user.UserName ?? string.Empty,
                    details: null,
                    cancellationToken);
            }
        }, cancellationToken);

    public async Task<string> CreateUserAsync(CreateIdentityAdminUserDto request, CancellationToken cancellationToken = default)
    {
        // The account and its role are written in one transaction: a grant that does not succeed
        // must leave no account behind, and a stop between the two writes must not leave an
        // account without the role the caller asked for. Disposing the transaction without a
        // commit rolls both writes back.
        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var user = new AppUser
        {
            UserName = request.Username,
            Email = request.Email,
            EmailConfirmed = true,
        };

        IdentityResult created;
        try
        {
            created = await users.CreateAsync(user, request.Password);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            // Two requests creating the same name at once both pass the duplicate check; the
            // unique index decides, and the loser is a conflict rather than a server error.
            throw new IdentityConflictException(IdentityConflictReason.IdentityExists);
        }

        if (!created.Succeeded)
        {
            if (created.Errors.Any(error => error.Code.StartsWith("Duplicate", StringComparison.Ordinal)))
                throw new IdentityConflictException(IdentityConflictReason.IdentityExists);

            // Identity rejected the data itself (weak password, invalid characters). Reporting this as
            // an authentication failure would tell the caller "wrong credentials" about a request that
            // had no credentials to be wrong — and would hide which field needs fixing.
            throw new IdentityValidationException(GroupByIdentityError(created.Errors));
        }

        if (request.SystemAdmin)
            await GrantSystemAdminRoleAsync(user);

        await RecordAsync(
            AdminAuditActions.UserCreated,
            user.Id,
            user.UserName ?? string.Empty,
            new Dictionary<string, string> { ["role"] = request.SystemAdmin ? "admin" : "user" },
            cancellationToken);

        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        return user.Id;
    }

    /// <summary>
    /// Grants the SystemAdmin role to the account created in the same transaction, creating the
    /// role when it is missing. A grant that does not succeed throws, and the transaction rolls
    /// the account back with it.
    /// </summary>
    private async Task GrantSystemAdminRoleAsync(AppUser user)
    {
        IdentityResult granted;
        try
        {
            if (!await roles.RoleExistsAsync(SystemAdminRole))
            {
                var createdRole = await roles.CreateAsync(new IdentityRole(SystemAdminRole));
                if (!createdRole.Succeeded && !await roles.RoleExistsAsync(SystemAdminRole))
                    throw new IdentityInvariantViolationException();
            }

            granted = await users.AddToRoleAsync(user, SystemAdminRole);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not IdentityInvariantViolationException)
        {
            throw new IdentityInvariantViolationException(exception);
        }

        if (!granted.Succeeded)
            throw new IdentityInvariantViolationException();
    }

    public async Task UpdateUserAsync(string userId, UpdateIdentityAdminUserDto request, CancellationToken cancellationToken = default)
    {
        var user = await users.FindByIdAsync(userId) ?? throw new IdentityAuthenticationException();
        var usernameBefore = user.UserName ?? string.Empty;
        var emailBefore = user.Email ?? string.Empty;

        // The edit and its audit entry share one transaction: assigning the fields alone did not
        // need one, but the entry has to be stored with the change or not at all.
        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        // Assign the fields and save once. SetUserNameAsync and SetEmailAsync both rotate the
        // security stamp, which would end the account's session on an edit that is not a sign-out;
        // assigning directly keeps the stamp, and the update still runs the identity validators.
        user.UserName = request.Username;
        user.Email = request.Email;

        IdentityResult updated;
        try
        {
            updated = await users.UpdateAsync(user);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            // The duplicate check passed before this write and the unique index refused it
            // afterwards, because another request took the name in between.
            throw new IdentityConflictException(IdentityConflictReason.IdentityExists);
        }

        if (!updated.Succeeded)
        {
            if (updated.Errors.Any(error => error.Code.StartsWith("Duplicate", StringComparison.Ordinal)))
                throw new IdentityConflictException(IdentityConflictReason.IdentityExists);

            throw new IdentityValidationException(GroupByIdentityError(updated.Errors));
        }

        var nameChanged = !string.Equals(usernameBefore, request.Username, StringComparison.Ordinal);
        var emailChanged = !string.Equals(emailBefore, request.Email, StringComparison.Ordinal);
        if (nameChanged || emailChanged)
        {
            var details = new Dictionary<string, string>(StringComparer.Ordinal);
            if (nameChanged)
            {
                details["usernameFrom"] = usernameBefore;
                details["usernameTo"] = request.Username;
            }
            if (emailChanged) details["emailChanged"] = "true";

            // The stored target name is the one held before the edit; the new name is in details.
            await RecordAsync(
                AdminAuditActions.UserUpdated,
                user.Id,
                usernameBefore,
                details,
                cancellationToken);
        }

        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
    }

    public Task SetSystemAdminAsync(string userId, bool enabled, CancellationToken cancellationToken = default) =>
        systemAdminLock.ExecuteAsync(async _ =>
        {
            var user = await users.FindByIdAsync(userId) ?? throw new IdentityAuthenticationException();
            var isAdmin = await users.IsInRoleAsync(user, SystemAdminRole);

            if (enabled == isAdmin) return;

            if (!enabled)
            {
                RefuseSelfAction(userId);
                await EnsureRemainingEnabledAdminAsync(user);
            }

            var mutation = enabled
                ? await users.AddToRoleAsync(user, SystemAdminRole)
                : await users.RemoveFromRoleAsync(user, SystemAdminRole);

            if (!mutation.Succeeded)
                throw new IdentityInvariantViolationException();

            // A role change must invalidate the tokens that carry the old role claim. Rotating
            // the stamp covers the access token; revoking the family covers renewal.
            await users.UpdateSecurityStampAsync(user);
            await refreshTokens.RevokeAllForUserAsync(user.Id, cancellationToken);

            await RecordAsync(
                enabled ? AdminAuditActions.AdminGranted : AdminAuditActions.AdminRevoked,
                user.Id,
                user.UserName ?? string.Empty,
                details: null,
                cancellationToken);
        }, cancellationToken);

    public async Task DeleteUserAsync(string userId, CancellationToken cancellationToken = default) =>
        await systemAdminLock.ExecuteAsync(async _ =>
        {
            var user = await users.FindByIdAsync(userId) ?? throw new IdentityAuthenticationException();
            var username = user.UserName ?? string.Empty;
            RefuseSelfAction(userId);

            var isAdmin = await users.IsInRoleAsync(user, SystemAdminRole);
            if (isAdmin) await EnsureRemainingEnabledAdminAsync(user);

            // Catalog rows carry owner_user_id with no foreign key to the identity table, so an
            // unconditional delete would leave servers, applications and dependencies pointing at
            // an account that no longer exists. Refuse while any owned row remains.
            var ownsCatalog =
                await dbContext.Servers.IgnoreQueryFilters().AnyAsync(row => row.OwnerUserId == userId, cancellationToken) ||
                await dbContext.Applications.IgnoreQueryFilters().AnyAsync(row => row.OwnerUserId == userId, cancellationToken) ||
                await dbContext.ExternalServices.IgnoreQueryFilters().AnyAsync(row => row.OwnerUserId == userId, cancellationToken) ||
                await dbContext.Labels.IgnoreQueryFilters().AnyAsync(row => row.OwnerUserId == userId, cancellationToken);
            if (ownsCatalog) throw new IdentityConflictException(IdentityConflictReason.OwnsCatalog);

            var mutation = await users.DeleteAsync(user);
            if (!mutation.Succeeded) throw new IdentityInvariantViolationException();

            // The identity row is gone, so no stamp check can run for its tokens. Revoke the
            // refresh rows explicitly, otherwise a session outlives the account it belongs to.
            await refreshTokens.RevokeAllForUserAsync(userId, cancellationToken);

            await RecordAsync(
                AdminAuditActions.UserDeleted,
                userId,
                username,
                details: null,
                cancellationToken);
        }, cancellationToken);

    public async Task<IdentityAdminUserDto?> GetUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        var user = await users.FindByIdAsync(userId);
        if (user is null) return null;

        return new IdentityAdminUserDto(
            user.Id,
            user.UserName ?? string.Empty,
            user.Email,
            IsEnabled(user),
            await users.IsInRoleAsync(user, SystemAdminRole));
    }

    /// <summary>
    /// Builds the audit entry for a completed change and saves it on the same context, so it is
    /// committed or rolled back with the change. The actor's name is read from the identity store
    /// rather than from the token, so it is the name the store holds when the change is made.
    /// </summary>
    private async Task RecordAsync(
        string action,
        string targetUserId,
        string targetUsername,
        IReadOnlyDictionary<string, string>? details,
        CancellationToken cancellationToken)
    {
        var actorUserId = currentUser.UserId ?? string.Empty;
        var actor = string.IsNullOrWhiteSpace(actorUserId) ? null : await users.FindByIdAsync(actorUserId);

        AdminAuditWriter.Add(
            dbContext,
            (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime,
            action,
            actorUserId,
            actor?.UserName ?? string.Empty,
            targetUserId,
            targetUsername,
            details);

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Administrative state only. LockoutEnd is deliberately not consulted: an account throttled
    /// for failed attempts is still enabled, and the admin list should say so.
    /// </summary>
    private static bool IsEnabled(AppUser user) => !user.IsDisabled;

    /// <summary>
    /// Identity reports errors per rule; the API answers per field. The rule name is not a field
    /// name, so it is mapped from the error code when recognisable, otherwise the error is reported
    /// against the request as a whole.
    /// </summary>
    private static IReadOnlyDictionary<string, string[]> GroupByIdentityError(
        IEnumerable<IdentityError> errors) =>
        errors
            .GroupBy(error => FieldFor(error.Code))
            .ToDictionary(
                group => group.Key,
                group => group.Select(error => error.Description).ToArray(),
                StringComparer.Ordinal);

    private static string FieldFor(string code) => code switch
    {
        var value when value.Contains("Password", StringComparison.Ordinal) => "password",
        var value when value.Contains("Email", StringComparison.Ordinal) => "email",
        var value when value.Contains("UserName", StringComparison.Ordinal) => "username",
        _ => "request",
    };

    /// <summary>
    /// Refuses a lock, a demotion or a deletion when there is no acting user to hold responsible,
    /// or when the acting user is the account being changed. Unlocking and promoting do not call
    /// this; an administrator who has locked the own account still needs a way back in.
    /// </summary>
    private void RefuseSelfAction(string targetUserId)
    {
        var actingUserId = currentUser.UserId;
        if (string.IsNullOrWhiteSpace(actingUserId) ||
            string.Equals(actingUserId, targetUserId, StringComparison.Ordinal))
            throw new IdentityConflictException(IdentityConflictReason.SelfAction);
    }

    /// <summary>
    /// The unique indexes on the identity table are the last word on duplicate names: a check
    /// before the write can pass for two requests at once, and then one of the two writes fails
    /// with this error instead of the duplicate result Identity reports.
    /// </summary>
    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                return true;
        }
        return false;
    }

    /// <summary>
    /// Refuses to remove the last enabled SystemAdmin, which would lock every
    /// administrator out of the product.
    /// </summary>
    private async Task EnsureRemainingEnabledAdminAsync(AppUser target)
    {
        if (!await users.IsInRoleAsync(target, SystemAdminRole)) return;

        var admins = await users.GetUsersInRoleAsync(SystemAdminRole);
        if (IsEnabled(target) && admins.Count(IsEnabled) <= 1)
            throw new IdentityConflictException(IdentityConflictReason.LastAdmin);
    }
}
