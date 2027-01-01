using AuditNode.Domain.Constants;

namespace AuditNode.Application.DTOs;

/// <summary>
/// A project scan: the server a project runs on, its services with their ports and the
/// dependencies between those services. Both <c>POST /api/v1/inventory/scan/preview</c> and
/// <c>POST /api/v1/inventory/scan</c> take this shape.
/// </summary>
public class ProjectScanRequestDto
{
    public string? Project { get; set; }
    public string? Environment { get; set; }
    public string? OwnerTeam { get; set; }
    public ProjectScanServerDto? Server { get; set; }
    public List<ProjectScanServiceDto>? Services { get; set; }
}

public class ProjectScanServerDto
{
    public string? Hostname { get; set; }
    public string? IpAddress { get; set; }
}

public class ProjectScanServiceDto
{
    public string? Name { get; set; }
    public List<ProjectScanPortDto>? Ports { get; set; }
    public List<ProjectScanDependencyDto>? DependsOn { get; set; }
}

public class ProjectScanPortDto
{
    public int Number { get; set; }
    public string? Protocol { get; set; }
    public bool Probe { get; set; }
    public string? Kind { get; set; } = ProbeKinds.Tcp;
    public string? HttpPath { get; set; }
}

public class ProjectScanDependencyDto
{
    public string? Service { get; set; }
    public int Port { get; set; }
}

public static class ProjectScanStates
{
    public const string New = "new";
    public const string Unchanged = "unchanged";
    public const string Conflict = "conflict";
}

public class ProjectScanAnswerDto
{
    public bool CanApply { get; set; }
    public List<ProjectScanServerResultDto> Servers { get; set; } = [];
    public List<ProjectScanApplicationResultDto> Applications { get; set; } = [];
    public List<ProjectScanPortResultDto> Ports { get; set; } = [];
    public List<ProjectScanDependencyResultDto> Dependencies { get; set; } = [];
    public List<ProjectScanMissingPortDto> Missing { get; set; } = [];
}

public class ProjectScanServerResultDto
{
    public string Hostname { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string? Message { get; set; }
}

public class ProjectScanApplicationResultDto
{
    public string AppCode { get; set; } = string.Empty;
    public string AppName { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string? Message { get; set; }
}

public class ProjectScanPortResultDto
{
    public Guid? PortMappingId { get; set; }
    public string AppCode { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int Number { get; set; }
    public string Protocol { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public bool ProbeEnabled { get; set; }
    public bool ProbeAllowed { get; set; }
    public string? Message { get; set; }
}

public class ProjectScanDependencyResultDto
{
    public string SourceAppCode { get; set; } = string.Empty;
    public string DestAppCode { get; set; } = string.Empty;
    public int Port { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Message { get; set; }
}

public class ProjectScanMissingPortDto
{
    public string AppCode { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int Number { get; set; }
}

public enum ProjectScanStatus
{
    Success,
    Invalid,
    Conflict,
    Failed
}

public sealed record ProjectScanResult(
    ProjectScanStatus Status,
    ProjectScanAnswerDto? Answer = null,
    string? Error = null);
