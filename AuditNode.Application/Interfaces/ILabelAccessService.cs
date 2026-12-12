using AuditNode.Application.DTOs;

namespace AuditNode.Application.Interfaces;

public interface ILabelAccessService
{
    Task<IReadOnlyList<Guid>> GetReadableServerIdsAsync(
        CatalogView view,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> GetEditableServerIdsAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> GetEditableApplicationIdsAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> GetReadableApplicationIdsAsync(
        CatalogView view,
        CancellationToken cancellationToken = default);

    Task<ResourceLabelAccessDto?> GetServerAccessAsync(
        Guid serverId,
        CancellationToken cancellationToken = default);

    Task<ResourceLabelAccessDto?> GetApplicationAccessAsync(
        Guid applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>The same rule for a named user, used when pushing to a connection.</summary>
    Task<ResourceLabelAccessDto?> GetServerAccessAsync(
        string userId,
        Guid serverId,
        CancellationToken cancellationToken = default);

    /// <summary>The same rule for a named user, used when pushing to a connection.</summary>
    Task<ResourceLabelAccessDto?> GetApplicationAccessAsync(
        string userId,
        Guid applicationId,
        CancellationToken cancellationToken = default);
}
