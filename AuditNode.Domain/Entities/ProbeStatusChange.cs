namespace AuditNode.Domain.Entities;

/// <summary>
/// One transition of a port's probe status, kept so the UI can answer "since when is it
/// down". Rows older than the configured retention window are pruned by the prober.
/// </summary>
public class ProbeStatusChange
{
    public Guid Id { get; set; }
    public Guid PortMappingId { get; set; }

    /// <summary>One of <see cref="Constants.ProbeStatuses"/>.</summary>
    public string OldStatus { get; set; } = Constants.ProbeStatuses.Unknown;

    /// <summary>One of <see cref="Constants.ProbeStatuses"/>.</summary>
    public string NewStatus { get; set; } = Constants.ProbeStatuses.Unknown;

    /// <summary>When the transition was observed.</summary>
    public DateTime At { get; set; }

    public PortMapping? PortMapping { get; set; }
}
