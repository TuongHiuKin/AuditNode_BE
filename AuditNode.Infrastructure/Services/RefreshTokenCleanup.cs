using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AuditNode.Infrastructure.Services;

/// <summary>
/// Retention settings for <c>refresh_tokens</c>. Bound from <c>Identity:RefreshTokenCleanup</c>;
/// the defaults live here so a deployment that configures nothing still cleans up.
/// </summary>
public sealed class RefreshTokenCleanupOptions
{
    public const string SectionName = "Identity:RefreshTokenCleanup";

    /// <summary>How often the purge runs.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(6);

    /// <summary>How long an expired row is kept before it is deleted.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(1);
}

/// <summary>
/// Deletes refresh tokens that expired longer ago than the retention period. Revoked rows stay
/// until they expire: reuse detection reads the family after a rotation.
/// </summary>
public static class RefreshTokenCleanup
{
    public const int BatchSize = 1000;

    /// <summary>
    /// Deletes in batches so a large backlog never holds one long transaction. Each batch is a
    /// set-based delete; the loop stops when the last batch comes back short or empty.
    /// </summary>
    public static async Task<int> PurgeExpiredAsync(
        AuditDbContext context,
        DateTimeOffset now,
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        var cutoff = now - retention;
        var deleted = 0;

        while (true)
        {
            var ids = await context.RefreshTokens
                .Where(token => token.ExpiresAt < cutoff)
                .OrderBy(token => token.ExpiresAt)
                .Select(token => token.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);

            if (ids.Count == 0) return deleted;

            deleted += await context.RefreshTokens
                .Where(token => ids.Contains(token.Id))
                .ExecuteDeleteAsync(cancellationToken);

            if (ids.Count < BatchSize) return deleted;
        }
    }
}
