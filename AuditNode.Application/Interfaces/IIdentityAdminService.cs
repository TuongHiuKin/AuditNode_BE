namespace AuditNode.Application.Interfaces;

public sealed record IdentityAdminUserDto(string Id, string Username, string? Email, bool Enabled, bool IsSystemAdmin = false);
public sealed record CreateIdentityAdminUserDto(string Username, string Email, string Password, bool SystemAdmin = false);
public sealed record UpdateIdentityAdminUserDto(string Username, string Email);
public interface IIdentityAdminService
{
    Task<IReadOnlyList<IdentityAdminUserDto>> ListUsersAsync(string? search, int first, int max, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up identities by exact username or exact email address, case-insensitively.
    ///
    /// Separate from the admin search on purpose. That one matches substrings for an administrator
    /// browsing the directory; this one answers "is this the person I am naming", for a caller who
    /// is not an administrator and must not be able to enumerate anything. It matches on the
    /// normalised columns Identity already maintains, so case-folding is the same one used for
    /// sign-in rather than a database collation that differs by provider.
    /// </summary>
    Task<IReadOnlyList<IdentityAdminUserDto>> FindUsersByExactIdentityAsync(
        string identifier, CancellationToken cancellationToken = default);
    Task SetEnabledAsync(string userId, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates an account and, when the request asks for it, grants the SystemAdmin role. The
    /// two happen together or not at all: a failed role grant removes the account it was for.
    /// Returns the identifier of the new account.
    /// </summary>
    Task<string> CreateUserAsync(CreateIdentityAdminUserDto request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the username and the email address of an account without ending its session: the
    /// fields are assigned and saved in one update, so the security stamp and the refresh tokens
    /// are untouched. Throws <see cref="IdentityAuthenticationException"/> for an unknown id.
    /// </summary>
    Task UpdateUserAsync(string userId, UpdateIdentityAdminUserDto request, CancellationToken cancellationToken = default);

    Task SetSystemAdminAsync(string userId, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>
    /// Permanently removes an identity.
    /// Throws <see cref="IdentityConflictException"/> when the user still owns catalog data,
    /// because catalog rows are partitioned by <c>owner_user_id</c> without a foreign key to the
    /// identity table; deleting the account would orphan that data silently.
    /// </summary>
    Task DeleteUserAsync(string userId, CancellationToken cancellationToken = default);

    Task<IdentityAdminUserDto?> GetUserAsync(string userId, CancellationToken cancellationToken = default);
}
