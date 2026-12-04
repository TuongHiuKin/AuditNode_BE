using AuditNode.Domain.Entities;

namespace AuditNode.Application.Interfaces;

public interface IRefreshTokenStore
{
    /// <summary>
    /// Issues a token. Pass an existing <paramref name="familyId"/> to continue a session, or
    /// null to start a new one (the token then becomes its own family root).
    /// </summary>
    Task<RefreshTokenIssue> CreateAsync(string userId, Guid? familyId = null, CancellationToken cancellationToken = default);

    Task<RefreshToken?> FindActiveAsync(string token, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up any row for this token, including revoked and rotated ones. Used to distinguish
    /// "we have never seen this value" from "this value was already spent", which is the
    /// difference between a bad request and a replay that must end the session.
    /// </summary>
    Task<RefreshToken?> FindByTokenAsync(string token, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes the row and reports whether this call is the one that revoked it. Two callers
    /// racing on the same token see exactly one <c>true</c>, which is what makes a refresh token
    /// single-use.
    /// </summary>
    Task<bool> RevokeAsync(RefreshToken token, CancellationToken cancellationToken = default);

    Task<int> RevokeAllForUserAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes every token in a sign-in session. Used when a logout or a replayed token must
    /// end one device's session without touching the user's other devices.
    /// </summary>
    Task<int> RevokeFamilyAsync(Guid familyId, CancellationToken cancellationToken = default);

    /// <summary>True while the session still has one unrevoked, unexpired token.</summary>
    Task<bool> HasActiveInFamilyAsync(Guid familyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when the token was already rotated away. A caller presenting such a token is
    /// replaying a stolen value, so the whole family has to go.
    /// </summary>
    Task<bool> IsReplayedAsync(RefreshToken token, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the successor of a rotated token so a later replay is identifiable as such
    /// rather than merely looking like an unknown token.
    /// </summary>
    Task MarkReplacedAsync(Guid tokenId, string replacementHash, CancellationToken cancellationToken = default);
}

public sealed record RefreshTokenIssue(string Token, int ExpiresIn, Guid FamilyId);

public interface IIdentityTokenIssuer
{
    /// <summary>
    /// Issues an access token bound to one sign-in session. <paramref name="securityStamp"/>
    /// lets the API detect a stamp change (password reset, force sign-out) without trusting the
    /// role claims baked in at issue time.
    /// </summary>
    AccessTokenIssue CreateAccessToken(
        string userId,
        string username,
        string? email,
        IEnumerable<string> roles,
        Guid sessionId,
        string securityStamp);
}

public sealed record AccessTokenIssue(string Token, int ExpiresIn);
