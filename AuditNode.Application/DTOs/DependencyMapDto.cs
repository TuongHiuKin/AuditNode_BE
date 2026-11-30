namespace AuditNode.Application.DTOs;

public class DependencyMapDto
{
    public List<ServerNodeDto> Servers { get; set; } = new();

    /// <summary>
    /// Third-party destinations that at least one readable dependency points at.
    /// Without these the canvas could draw the edge but not the node, so a client that
    /// reloaded lost every external dependency it had recorded.
    /// </summary>
    public List<ExternalServiceNodeDto> ExternalServices { get; set; } = new();

    public List<ConnectionDto> Connections { get; set; } = new();
    public List<RestrictedDependencyNodeDto> RestrictedNodes { get; set; } = new();
}

public sealed record ExternalServiceNodeDto(
    Guid Id,
    string Name,
    string Kind,
    string? Provider,
    string? Endpoint,
    string? Protocol,
    int? Port,
    string Environment,
    int DependentApplicationCount);

public sealed record RestrictedDependencyNodeDto(Guid Id, string DisplayName = "External Resource (Restricted)", bool IsRestricted = true);

public class ConnectionDto
{
    public Guid Id { get; set; }
    public Guid SourceAppId { get; set; }

    /// <summary>Null when <see cref="ExternalServiceId"/> names the destination instead.</summary>
    public Guid? TargetAppId { get; set; }

    /// <summary>Null when <see cref="ExternalServiceId"/> names the destination instead.</summary>
    public Guid? DestinationPortMappingId { get; set; }

    /// <summary>Null when <see cref="ExternalServiceId"/> names the destination instead.</summary>
    public Guid? DestinationServerId { get; set; }

    /// <summary>Set for a third-party destination; null for an internal deployment pair.</summary>
    public Guid? ExternalServiceId { get; set; }

    public string ConnectionType { get; set; } = string.Empty;
    public bool IsRestricted { get; set; }
    public bool CanEdit { get; set; }
}
