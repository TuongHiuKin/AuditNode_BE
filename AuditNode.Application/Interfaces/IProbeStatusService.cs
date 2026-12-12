using AuditNode.Application.DTOs;

namespace AuditNode.Application.Interfaces;

public interface IProbeStatusService
{
    /// <summary>Every port mapping the caller can read, with its latest status.</summary>
    Task<IReadOnlyList<ProbeStatusDto>> GetVisibleAsync(CancellationToken cancellationToken = default);

    /// <summary>Transitions inside the retention window, or null when the caller cannot read the port.</summary>
    Task<IReadOnlyList<ProbeStatusChangeDto>?> GetHistoryAsync(
        Guid portMappingId,
        CancellationToken cancellationToken = default);

    Task<ProbeSettingsResult> UpdateSettingsAsync(
        Guid portMappingId,
        UpdateProbeSettingsDto dto,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a named user may read this port mapping. Used when a change is pushed to a
    /// connection, so access is evaluated at send time rather than at connect time.
    /// </summary>
    Task<bool> CanReadAsync(
        string userId,
        Guid portMappingId,
        CancellationToken cancellationToken = default);
}
