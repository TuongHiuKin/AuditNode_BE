using AuditNode.Application.DTOs;

namespace AuditNode.Application.Interfaces;

public interface IDeploymentMoveService
{
    /// <summary>Reports the conflicts a move would hit without changing anything.</summary>
    Task<MoveDeploymentsResult> PreviewMoveAsync(
        MoveDeploymentsRequestDto? request,
        CancellationToken cancellationToken = default);

    /// <summary>Moves every listed deployment to the target server in one transaction, or none.</summary>
    Task<MoveDeploymentsResult> MoveAsync(
        MoveDeploymentsRequestDto? request,
        CancellationToken cancellationToken = default);
}
