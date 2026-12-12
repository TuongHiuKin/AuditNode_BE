using AuditNode.Domain.Constants;

namespace AuditNode.Application.DTOs;

/// <summary>Current probe state of one port mapping the caller can see.</summary>
public sealed record ProbeStatusDto(
    Guid PortMappingId,
    Guid ServerId,
    string ServerHostname,
    string ServerIpAddress,
    Guid ApplicationId,
    string AppCode,
    string AppName,
    int PortNumber,
    string Protocol,
    bool ProbeEnabled,
    string ProbeKind,
    string? ProbeHttpPath,
    string Status,
    int? LatencyMs,
    DateTime? CheckedAt,
    DateTime? ChangedAt,
    bool CanEdit);

/// <summary>One probe status transition inside the retention window.</summary>
public sealed record ProbeStatusChangeDto(string OldStatus, string NewStatus, DateTime At);

/// <summary>What a caller may change about probing on one port mapping.</summary>
public sealed class UpdateProbeSettingsDto
{
    public bool Enabled { get; set; }

    public string Kind { get; set; } = ProbeKinds.Tcp;

    /// <summary>Relative path requested by an HTTP probe; ignored for TCP.</summary>
    public string? HttpPath { get; set; }
}

public enum ProbeSettingsStatus
{
    Success,
    InvalidRequest,
    NotFound,
    Forbidden
}

public sealed record ProbeSettingsResult(ProbeSettingsStatus Status, ProbeStatusDto? Mapping = null);

/// <summary>Read model of one port mapping and its latest probe result.</summary>
public sealed record ProbeStatusRow(
    Guid PortMappingId,
    Guid ServerId,
    string ServerHostname,
    string ServerIpAddress,
    Guid ApplicationId,
    string AppCode,
    string AppName,
    int PortNumber,
    string Protocol,
    bool ProbeEnabled,
    string ProbeKind,
    string? ProbeHttpPath,
    string? Status,
    int? LatencyMs,
    DateTime? CheckedAt,
    DateTime? ChangedAt);
