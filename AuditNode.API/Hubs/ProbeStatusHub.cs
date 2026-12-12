using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace AuditNode.API.Hubs;

/// <summary>
/// The live probe status channel. Connections are authenticated the same way the REST API is: a
/// token that carries a live session. Clients only receive; every change arrives from the prober
/// through <c>IProbeStatusChangePublisher</c>.
/// </summary>
[Authorize]
public sealed class ProbeStatusHub(ProbeStatusConnections connections) : Hub
{
    /// <summary>The route the client connects to and the API documents.</summary>
    public const string Route = "/api/v1/probe-status/hub";

    public override async Task OnConnectedAsync()
    {
        var userId = UserId(Context);
        if (!string.IsNullOrWhiteSpace(userId)) connections.Add(userId, Context.ConnectionId);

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
}
