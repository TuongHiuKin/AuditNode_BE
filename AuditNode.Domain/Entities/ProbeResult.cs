namespace AuditNode.Domain.Entities;

/// <summary>
/// Latest probe outcome for one port mapping. The prober keeps exactly one row per port
/// mapping and moves the previous status into <see cref="ProbeStatusChange"/> when it
/// changes, so "is it up now" never needs a history scan.
/// </summary>
public class ProbeResult
{
    public Guid Id { get; set; }
    public Guid PortMappingId { get; set; }

    /// <summary>One of <see cref="Constants.ProbeStatuses"/>.</summary>
    public string Status { get; set; } = Constants.ProbeStatuses.Unknown;

    /// <summary>Round-trip time of the last check, in milliseconds; null when the check failed.</summary>
    public int? LatencyMs { get; set; }

    /// <summary>When the prober last checked this port.</summary>
    public DateTime CheckedAt { get; set; }

    /// <summary>When <see cref="Status"/> last changed value.</summary>
    public DateTime ChangedAt { get; set; }

    public PortMapping? PortMapping { get; set; }
}
