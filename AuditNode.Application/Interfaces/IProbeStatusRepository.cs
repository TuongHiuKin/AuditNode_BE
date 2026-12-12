using AuditNode.Application.DTOs;
using AuditNode.Domain.Entities;

namespace AuditNode.Application.Interfaces;

public interface IProbeStatusRepository
{
    Task<IReadOnlyList<ProbeStatusRow>> GetRowsAsync(
        IReadOnlyCollection<Guid> serverIds,
        IReadOnlyCollection<Guid> applicationIds,
        CancellationToken cancellationToken = default);

    Task<ProbeStatusRow?> GetRowAsync(Guid portMappingId, CancellationToken cancellationToken = default);

    Task<PortMapping?> FindPortMappingAsync(Guid portMappingId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProbeStatusChangeDto>> GetHistoryAsync(
        Guid portMappingId,
        DateTime since,
        CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
