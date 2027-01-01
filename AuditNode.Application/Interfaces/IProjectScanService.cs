using AuditNode.Application.DTOs;

namespace AuditNode.Application.Interfaces;

/// <summary>
/// Plans a project scan against the caller's catalog and applies it. A scan only adds: it
/// never deletes or changes an existing row.
/// </summary>
public interface IProjectScanService
{
    Task<ProjectScanResult> PreviewAsync(ProjectScanRequestDto request, CancellationToken cancellationToken = default);

    Task<ProjectScanResult> ApplyAsync(ProjectScanRequestDto request, CancellationToken cancellationToken = default);
}
