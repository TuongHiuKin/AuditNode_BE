using AuditNode.API.Hubs;
using AuditNode.API.Security;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;

namespace AuditNode.API.Services;

/// <summary>
/// Pushes a recorded probe transition to the open hub connections whose user may read the port
/// mapping. Two rules are re-evaluated here, per push, rather than when the connection opened: the
/// session must still be live (a signed-out, disabled or stamp-rotated session is closed and gets
/// nothing), and the catalog grant must still cover the port mapping.
/// </summary>
public sealed class SignalRProbeStatusPublisher(
    IHubContext<ProbeStatusHub> hub,
    ProbeStatusConnections connections,
    IProbeStatusService probeStatus,
    UserManager<AppUser> users,
    IRefreshTokenStore tokenStore,
    ILogger<SignalRProbeStatusPublisher> logger) : IProbeStatusChangePublisher
{
    /// <summary>The client event name; the FE client subscribes to this exact string.</summary>
    public const string EventName = "probeStatusChanged";

    public async Task PublishAsync(ProbeStatusChangeNotice notice, CancellationToken cancellationToken = default)
    {
        foreach (var session in connections.Snapshot())
        {
            if (session.Clients.Count == 0) continue;

            try
            {
                var ended = await SessionLiveness.CheckAsync(
                    users,
                    tokenStore,
                    session.UserId,
                    session.SessionId.ToString(),
                    session.SecurityStamp,
                    cancellationToken);

                if (ended is not null)
                {
                    connections.Abort(session);
                    continue;
                }

                if (!await probeStatus.CanReadAsync(session.UserId, notice.PortMappingId, cancellationToken))
                    continue;

                await hub.Clients.Clients(session.ConnectionIds)
                    .SendAsync(EventName, notice, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // One recipient that cannot be reached must not stop the round or the others.
                logger.LogWarning(exception, "Could not push a probe status change to one connection");
            }
        }
    }
}
