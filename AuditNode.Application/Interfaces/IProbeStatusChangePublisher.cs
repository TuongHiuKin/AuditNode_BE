using AuditNode.Application.DTOs;

namespace AuditNode.Application.Interfaces;

/// <summary>
/// Delivers a recorded probe transition to whoever is listening. The prober only depends on this,
/// so a round can be exercised without a live channel.
/// </summary>
public interface IProbeStatusChangePublisher
{
    Task PublishAsync(ProbeStatusChangeNotice notice, CancellationToken cancellationToken = default);
}
