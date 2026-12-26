namespace AuditNode.Domain.Constants;

/// <summary>
/// The actions an administrative audit entry records. The same list is what the <c>action</c>
/// filter of the audit log accepts, so the writers and the query check cannot drift apart.
/// </summary>
public static class AdminAuditActions
{
    public const string UserCreated = "user_created";
    public const string UserUpdated = "user_updated";
    public const string UserLocked = "user_locked";
    public const string UserUnlocked = "user_unlocked";
    public const string AdminGranted = "admin_granted";
    public const string AdminRevoked = "admin_revoked";
    public const string UserDeleted = "user_deleted";
    public const string GrantCreated = "grant_created";
    public const string GrantUpdated = "grant_updated";
    public const string GrantRevoked = "grant_revoked";

    public static readonly IReadOnlyList<string> All =
    [
        UserCreated, UserUpdated, UserLocked, UserUnlocked, AdminGranted, AdminRevoked,
        UserDeleted, GrantCreated, GrantUpdated, GrantRevoked,
    ];

    public static bool IsKnown(string? action) =>
        action is not null && All.Contains(action, StringComparer.Ordinal);
}
