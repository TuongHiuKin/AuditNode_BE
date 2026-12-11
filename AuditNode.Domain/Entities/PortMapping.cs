namespace AuditNode.Domain.Entities;

public class PortMapping
{
    public Guid Id { get; set; }
    public string? OwnerUserId { get; set; }
    public Guid ServerId { get; set; }
    public Guid AppId { get; set; }
    public int PortNumber { get; set; }
    public string Protocol { get; set; } = string.Empty;

    /// <summary>
    /// Whether the runtime prober contacts this port. Off by default: nothing is probed
    /// until the owner asks for it.
    /// </summary>
    public bool ProbeEnabled { get; set; }

    /// <summary>One of <see cref="Constants.ProbeKinds"/>; TCP connects, HTTP sends a GET.</summary>
    public string ProbeKind { get; set; } = Constants.ProbeKinds.Tcp;

    /// <summary>Relative path the HTTP probe requests. Null for TCP probes.</summary>
    public string? ProbeHttpPath { get; set; }

    // Navigation properties
    public Server? Server { get; set; }
    public Application? Application { get; set; }
    public ProbeResult? ProbeResult { get; set; }
    public ICollection<ProbeStatusChange> ProbeStatusChanges { get; set; } = new List<ProbeStatusChange>();
    public ICollection<AppDependency> AppDependencies { get; set; } = new List<AppDependency>();
}
