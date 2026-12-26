using AuditNode.Application.DTOs;

namespace AuditNode.Application.Interfaces;

/// <summary>
/// Reads the administrative audit log, newest first.
/// </summary>
public interface IAdminAuditLogService
{
    /// <param name="action">One of <see cref="Domain.Constants.AdminAuditActions.All"/>, or null for every action.</param>
    /// <param name="user">
    /// Case-insensitive part of the actor's or the target's name, or null. Every character is
    /// matched literally: <c>%</c> and <c>_</c> are ordinary characters, not wildcards.
    /// </param>
    Task<IReadOnlyList<AdminAuditLogEntryDto>> ListAsync(
        int first,
        int max,
        string? action,
        string? user,
        CancellationToken cancellationToken = default);
}
