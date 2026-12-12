using AuditNode.API.Hubs;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using Microsoft.AspNetCore.SignalR;

namespace AuditNode.API.Services;

/// <summary>
/// Pushes a recorded probe transition to the open hub connections whose user may read the port
/// mapping. The catalog rule is re-evaluated here, per push, rather than when the connection
/// opened: a grant revoked while a tab is open stops the changes that follow it.
/// </summary>
public sealed class SignalRProbeStatusPublisher(
    IHubContext<ProbeStatusHub> hub,
    ProbeStatusConnections connections,
    IProbeStatusService probeStatus,
    ILogger<SignalRProbeStatusPublisher> logger) : IProbeStatusChangePublisher
{
    /// <summary>The client event name; the FE client subscribes to this exact string.</summary>
    public const string EventName = "probeStatusChanged";

    public async Task PublishAsync(ProbeStatusChangeNotice notice, CancellationToken cancellationToken = default)
    {
        foreach (var recipient in connections.Snapshot())
        {
            if (recipient.ConnectionIds.Count == 0) continue;

            try
            {
                if (!await probeStatus.CanReadAsync(recipient.UserId, notice.PortMappingId, cancellationToken))
                    continue;

                await hub.Clients.Clients(recipient.ConnectionIds)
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
