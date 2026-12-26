using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AuditNode.Infrastructure.Services;

/// <summary>
/// Reads the administrative audit log. The entries are written by the administration services
/// through <see cref="AdminAuditWriter"/>; nothing on this path changes a row.
/// </summary>
public sealed class AdminAuditLogService(AuditDbContext context) : IAdminAuditLogService
{
    public async Task<IReadOnlyList<AdminAuditLogEntryDto>> ListAsync(
        int first,
        int max,
        string? action,
        string? user,
        CancellationToken cancellationToken = default)
    {
        IQueryable<AdminAuditEntry> query = context.AdminAuditEntries.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(action))
            query = query.Where(entry => entry.Action == action);

        if (!string.IsNullOrWhiteSpace(user))
        {
            // Lowercased substring rather than ILIKE: LIKE wildcards stay ordinary characters and
            // the match ignores case without depending on a database collation.
            var needle = user.Trim().ToLower();
            query = query.Where(entry =>
                entry.ActorUsername.ToLower().Contains(needle) ||
                entry.TargetUsername.ToLower().Contains(needle));
        }

        var rows = await query
            .OrderByDescending(entry => entry.At)
            .ThenByDescending(entry => entry.Id)
            .Skip(first)
            .Take(max)
            .ToListAsync(cancellationToken);

        return rows.Select(entry => new AdminAuditLogEntryDto(
            entry.Id,
            DateTime.SpecifyKind(entry.At, DateTimeKind.Utc),
            entry.ActorUserId,
            entry.ActorUsername,
            entry.Action,
            entry.TargetUserId,
            entry.TargetUsername,
            entry.Details)).ToList();
    }
}
