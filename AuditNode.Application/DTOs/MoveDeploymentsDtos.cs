namespace AuditNode.Application.DTOs;

public static class MoveConflictKinds
{
    public const string PortInUse = "port_in_use";
    public const string DuplicateInRequest = "duplicate_in_request";
    public const string AlreadyOnTarget = "already_on_target";
}

public enum MoveDeploymentsStatus
{
    Success,
    InvalidRequest,
    NotFound,
    Forbidden,
    Conflict
}

public sealed record MoveDeploymentsResult(
    MoveDeploymentsStatus Status,
    MoveDeploymentsResponseDto? Response = null);

public sealed class MoveDeploymentsRequestDto
{
    public Guid TargetServerId { get; set; }
    public List<MoveDeploymentItemDto>? Items { get; set; }
}

public sealed class MoveDeploymentItemDto
{
    public Guid PortMappingId { get; set; }
    public int? PortNumber { get; set; }
}

public sealed class MoveDeploymentsResponseDto
{
    public IReadOnlyList<MoveDeploymentItemResponseDto> Items { get; init; } = [];
}

public sealed class MoveDeploymentItemResponseDto
{
    public Guid PortMappingId { get; init; }
    public Guid ApplicationId { get; init; }
    public string ApplicationName { get; init; } = string.Empty;
    public Guid CurrentServerId { get; init; }
    public string CurrentServerHostname { get; init; } = string.Empty;
    public int CurrentPort { get; init; }
    public int TargetPort { get; init; }
    public string? Conflict { get; init; }
    public string? ConflictApplicationName { get; init; }
}
