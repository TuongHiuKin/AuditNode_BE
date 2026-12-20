using System.Security.Claims;
using AuditNode.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace AuditNode.API.Hubs;

/// <summary>
/// The live probe status channel. Connections are authenticated the same way the REST API is: a
/// token that carries a live session. Clients only receive; every change arrives from the prober
/// through <c>IProbeStatusChangePublisher</c>.
///
/// A connection outlives the request that authenticated it, so the session id and security stamp
/// it was opened with are kept next to it. The publisher re-reads both before each send and closes
/// a connection whose session has ended.
/// </summary>
[Authorize]
public sealed class ProbeStatusHub(ProbeStatusConnections connections) : Hub
{
    /// <summary>The route the client connects to and the API documents.</summary>
    public const string Route = "/api/v1/probe-status/hub";

    public override async Task OnConnectedAsync()
    {
        var userId = UserId(Context);
        var sessionId = SessionId(Context);

        // The JWT handler refuses a token without a session before the hub is reached, so the
        // null checks only keep an untracked connection from ever receiving a push.
        if (!string.IsNullOrWhiteSpace(userId) && sessionId is not null)
        {
            connections.Add(
                userId,
                sessionId.Value,
                Context.User?.FindFirst(IdentityTokenIssuer.SecurityStampClaim)?.Value ?? string.Empty,
                Context.ConnectionId,
                Context.Abort);
        }

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var userId = UserId(Context);
        if (!string.IsNullOrWhiteSpace(userId)) connections.Remove(userId, Context.ConnectionId);

        await base.OnDisconnectedAsync(exception);
    }

    private static string? UserId(HubCallerContext context) =>
        context.UserIdentifier
        ?? context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
        ?? context.User?.FindFirst("sub")?.Value;

    private static Guid? SessionId(HubCallerContext context) =>
        Guid.TryParse(context.User?.FindFirst(IdentityTokenIssuer.SessionIdClaim)?.Value, out var sessionId)
            ? sessionId
            : null;
}
