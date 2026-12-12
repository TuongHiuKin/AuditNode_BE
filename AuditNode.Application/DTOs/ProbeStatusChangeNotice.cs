namespace AuditNode.Application.DTOs;

/// <summary>
/// One probe transition as it is pushed to connected clients. It carries the stored state rather
/// than the caller's view of it, because the recipients of a single change see different catalogs.
/// </summary>
public sealed record ProbeStatusChangeNotice(
    Guid PortMappingId,
    string OldStatus,
    string NewStatus,
    int? LatencyMs,
    DateTime CheckedAt,
    DateTime ChangedAt);
