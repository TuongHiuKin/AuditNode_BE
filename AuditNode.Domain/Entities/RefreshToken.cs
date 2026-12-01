namespace AuditNode.Domain.Entities;

/// <summary>
/// Opaque refresh token. Stored hashed so a database read cannot mint sessions.
/// Rotated on every refresh; revoked rows are kept for audit rather than deleted.
///
/// <see cref="FamilyId"/> groups every token descended from one sign-in. Rotation keeps the
/// family, so a stolen token that is replayed later can revoke the whole session at once, and
/// signing out on one device can leave other devices signed in.
/// </summary>
public class RefreshToken
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Sign-in session. Stable across rotations; shared by every token of one login.</summary>
    public Guid FamilyId { get; set; } = Guid.NewGuid();

    public string UserId { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? ReplacedByTokenHash { get; set; }
}
