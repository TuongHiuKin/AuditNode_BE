using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AuditNode.Infrastructure.Repositories;

public sealed class ProbeStatusRepository(AuditDbContext context) : IProbeStatusRepository
{
    public async Task<IReadOnlyList<ProbeStatusRow>> GetRowsAsync(
        IReadOnlyCollection<Guid> serverIds,
        IReadOnlyCollection<Guid> applicationIds,
        CancellationToken cancellationToken = default)
    {
        if (serverIds.Count == 0 || applicationIds.Count == 0) return [];

        var mappings = context.PortMappings.IgnoreQueryFilters().AsNoTracking()
            .Where(mapping => serverIds.Contains(mapping.ServerId) && applicationIds.Contains(mapping.AppId));

        var ordered = mappings
            .OrderBy(mapping => mapping.Server!.Hostname)
            .ThenBy(mapping => mapping.PortNumber);

        return await Project(ordered).ToListAsync(cancellationToken);
    }

    public async Task<ProbeStatusRow?> GetRowAsync(Guid portMappingId, CancellationToken cancellationToken = default) =>
        await Project(context.PortMappings.IgnoreQueryFilters().AsNoTracking()
                .Where(mapping => mapping.Id == portMappingId))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<PortMapping?> FindPortMappingAsync(
        Guid portMappingId, CancellationToken cancellationToken = default) =>
        await context.PortMappings.SingleOrDefaultAsync(mapping => mapping.Id == portMappingId, cancellationToken);

    public async Task<IReadOnlyList<ProbeStatusChangeDto>> GetHistoryAsync(
        Guid portMappingId, DateTime since, CancellationToken cancellationToken = default) =>
        await context.ProbeStatusChanges.IgnoreQueryFilters().AsNoTracking()
            .Where(change => change.PortMappingId == portMappingId && change.At >= since)
            .OrderBy(change => change.At)
            .Select(change => new ProbeStatusChangeDto(change.OldStatus, change.NewStatus, change.At))
            .ToListAsync(cancellationToken);

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) =>
        context.SaveChangesAsync(cancellationToken);

    private static IQueryable<ProbeStatusRow> Project(IQueryable<PortMapping> mappings) =>
        mappings
            .Where(mapping => mapping.Server != null && mapping.Application != null)
            .Select(mapping => new ProbeStatusRow(
                mapping.Id,
                mapping.ServerId,
                mapping.Server!.Hostname,
                mapping.Server.IpAddress,
                mapping.AppId,
                mapping.Application!.AppCode,
                mapping.Application.AppName,
                mapping.PortNumber,
                mapping.Protocol,
                mapping.ProbeEnabled,
                mapping.ProbeKind,
                mapping.ProbeHttpPath,
                mapping.ProbeResult == null ? null : mapping.ProbeResult.Status,
                mapping.ProbeResult == null ? null : mapping.ProbeResult.LatencyMs,
                mapping.ProbeResult == null ? null : (DateTime?)mapping.ProbeResult.CheckedAt,
                mapping.ProbeResult == null ? null : (DateTime?)mapping.ProbeResult.ChangedAt));
}
