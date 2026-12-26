using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;

namespace AuditNode.Infrastructure.Services;

/// <summary>
/// The one place an administrative audit entry is built and added. The entry goes onto the
/// caller's <see cref="AuditDbContext"/>, so it joins the transaction that holds the change it
/// records: both are stored or neither is.
/// </summary>
public static class AdminAuditWriter
{
    public static AdminAuditEntry Add(
        AuditDbContext context,
        DateTime at,
        string action,
        string actorUserId,
        string actorUsername,
        string targetUserId,
        string targetUsername,
        IReadOnlyDictionary<string, string>? details = null)
    {
        var entry = new AdminAuditEntry
        {
            Id = Guid.NewGuid(),
            At = at,
            ActorUserId = actorUserId,
            ActorUsername = actorUsername,
            Action = action,
            TargetUserId = targetUserId,
            TargetUsername = targetUsername,
            Details = details is null || details.Count == 0
                ? null
                : details.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
        };
        context.AdminAuditEntries.Add(entry);
        return entry;
    }
}
