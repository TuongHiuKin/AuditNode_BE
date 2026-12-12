using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Runtime;
using Microsoft.Extensions.Options;

namespace AuditNode.Infrastructure.Services;

/// <summary>
/// Probe status follows the catalog rules: a caller reads every port mapping whose application and
/// server they own or hold a label grant on, and changes settings only where they may edit both.
/// </summary>
public sealed class ProbeStatusService(
    IProbeStatusRepository repository,
    ILabelAccessService labelAccess,
    IOptions<RuntimeProbeOptions> options,
    TimeProvider timeProvider) : IProbeStatusService
{
    public async Task<IReadOnlyList<ProbeStatusDto>> GetVisibleAsync(CancellationToken cancellationToken = default)
    {
        var serverIds = await ReadableIdsAsync(isServer: true, cancellationToken);
        var applicationIds = await ReadableIdsAsync(isServer: false, cancellationToken);
        if (serverIds.Count == 0 || applicationIds.Count == 0) return [];

        var editableServers = (await labelAccess.GetEditableServerIdsAsync(cancellationToken)).ToHashSet();
        var editableApplications = (await labelAccess.GetEditableApplicationIdsAsync(cancellationToken)).ToHashSet();
        var rows = await repository.GetRowsAsync(serverIds, applicationIds, cancellationToken);

        return rows
            .Select(row => Map(
                row,
                editableServers.Contains(row.ServerId) && editableApplications.Contains(row.ApplicationId)))
            .ToList();
    }

    public async Task<IReadOnlyList<ProbeStatusChangeDto>?> GetHistoryAsync(
        Guid portMappingId, CancellationToken cancellationToken = default)
    {
        if (portMappingId == Guid.Empty) return null;

        var mapping = await repository.FindPortMappingAsync(portMappingId, cancellationToken);
        if (mapping is null) return null;
        if (!await CanReadAsync(mapping, cancellationToken)) return null;

        var since = timeProvider.GetUtcNow().UtcDateTime.AddHours(-options.Value.HistoryHours);
        return await repository.GetHistoryAsync(portMappingId, since, cancellationToken);
    }

    public async Task<ProbeSettingsResult> UpdateSettingsAsync(
        Guid portMappingId, UpdateProbeSettingsDto dto, CancellationToken cancellationToken = default)
    {
        if (portMappingId == Guid.Empty) return new(ProbeSettingsStatus.InvalidRequest);

        var kind = ProbeKinds.All.FirstOrDefault(candidate =>
            string.Equals(candidate, dto.Kind, StringComparison.OrdinalIgnoreCase));
        if (kind is null || !IsValidPath(dto.HttpPath)) return new(ProbeSettingsStatus.InvalidRequest);

        var mapping = await repository.FindPortMappingAsync(portMappingId, cancellationToken);
        if (mapping is null) return new(ProbeSettingsStatus.NotFound);

        var applicationAccess = await labelAccess.GetApplicationAccessAsync(mapping.AppId, cancellationToken);
        var serverAccess = await labelAccess.GetServerAccessAsync(mapping.ServerId, cancellationToken);
        if (applicationAccess is null || serverAccess is null) return new(ProbeSettingsStatus.NotFound);
        if (!applicationAccess.Capabilities.CanEditProperties ||
            !serverAccess.Capabilities.CanEditProperties ||
            !string.Equals(applicationAccess.OwnerUserId, serverAccess.OwnerUserId, StringComparison.Ordinal))
            return new(ProbeSettingsStatus.Forbidden);

        mapping.ProbeEnabled = dto.Enabled;
        mapping.ProbeKind = kind;
        mapping.ProbeHttpPath = string.Equals(kind, ProbeKinds.Http, StringComparison.Ordinal) ? dto.HttpPath : null;
        await repository.SaveChangesAsync(cancellationToken);

        var stored = await repository.GetRowAsync(portMappingId, cancellationToken);
        return new(ProbeSettingsStatus.Success, stored is null ? null : Map(stored, canEdit: true));
    }

    private async Task<bool> CanReadAsync(PortMapping mapping, CancellationToken cancellationToken)
    {
        var applicationAccess = await labelAccess.GetApplicationAccessAsync(mapping.AppId, cancellationToken);
        if (applicationAccess is null) return false;
        var serverAccess = await labelAccess.GetServerAccessAsync(mapping.ServerId, cancellationToken);
        return serverAccess is not null;
    }

    private async Task<IReadOnlyCollection<Guid>> ReadableIdsAsync(bool isServer, CancellationToken cancellationToken)
    {
        var owned = isServer
            ? await labelAccess.GetReadableServerIdsAsync(CatalogView.Mine, cancellationToken)
            : await labelAccess.GetReadableApplicationIdsAsync(CatalogView.Mine, cancellationToken);
        var shared = isServer
            ? await labelAccess.GetReadableServerIdsAsync(CatalogView.Shared, cancellationToken)
            : await labelAccess.GetReadableApplicationIdsAsync(CatalogView.Shared, cancellationToken);

        return owned.Concat(shared).Distinct().ToList();
    }

    private static bool IsValidPath(string? path) =>
        path is null || (path.Length <= 500 && path.StartsWith('/'));

    private static ProbeStatusDto Map(ProbeStatusRow row, bool canEdit) =>
        new(
            row.PortMappingId,
            row.ServerId,
            row.ServerHostname,
            row.ServerIpAddress,
            row.ApplicationId,
            row.AppCode,
            row.AppName,
            row.PortNumber,
            row.Protocol,
            row.ProbeEnabled,
            row.ProbeKind,
            row.ProbeHttpPath,
            string.IsNullOrWhiteSpace(row.Status) ? ProbeStatuses.Unknown : row.Status,
            row.LatencyMs,
            row.CheckedAt,
            row.ChangedAt,
            canEdit);
}
