using AuditNode.Application.Interfaces;
using AuditNode.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;

namespace AuditNode.API.Security;

/// <summary>
/// The part of a token's meaning that a JWT cannot carry: which session issued it, and whether
/// that session is still live. The state is read from the database on every check and never
/// cached, because noticing a change that happened after the token was minted is the whole point.
///
/// Two callers need the same answer: the JWT handler, once per request, and the hub publisher,
/// once per session per push. A hub connection outlives the request that opened it, so without
/// the second caller a signed-out or disabled user would keep receiving changes until the access
/// token expired.
/// </summary>
internal static class SessionLiveness
{
    /// <summary>
    /// Null when the session may continue; otherwise the reason it may not, worded as the
    /// authentication failure descriptions the API already returns.
    /// </summary>
    public static async Task<string?> CheckAsync(
        UserManager<AppUser> users,
        IRefreshTokenStore tokenStore,
        string? userId,
        string? sessionClaim,
        string? stampClaim,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId) ||
            string.IsNullOrWhiteSpace(sessionClaim) ||
            string.IsNullOrWhiteSpace(stampClaim))
        {
            // Tokens minted before sessions existed carry no sid/sst. Rejecting them is
            // deliberate: they cannot be revoked, so honouring them would leave a permanent
            // hole. The user refreshes or signs in again.
            return "Token is not bound to a session.";
        }

        if (!Guid.TryParse(sessionClaim, out var sessionId)) return "Session claim is malformed.";

        var user = await users.FindByIdAsync(userId);
        if (user is null) return "User no longer exists.";

        if (!string.Equals(user.SecurityStamp ?? string.Empty, stampClaim, StringComparison.Ordinal))
            return "Security stamp changed.";

        // Administrative disablement, not LockoutEnd. Identity writes LockoutEnd when it
        // throttles failed passwords, and that is something anyone who knows a username can
        // trigger — honouring it here would let a stranger end the real user's session by
        // guessing wrong ten times.
        if (user.IsDisabled) return "User is disabled.";

        if (!await tokenStore.HasActiveInFamilyAsync(sessionId, cancellationToken))
            return "Session has no live refresh token.";

        return null;
    }
}
