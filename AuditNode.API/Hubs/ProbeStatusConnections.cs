using System.Collections.Concurrent;

namespace AuditNode.API.Hubs;

/// <summary>
/// The open hub connections, grouped by the authenticated user that owns them. A push needs the
/// connection ids rather than the user ids because the visibility rule is evaluated per push; the
/// dictionary is kept per user so a disconnect only removes its own entry.
/// </summary>
public sealed class ProbeStatusConnections
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _byUser =
        new(StringComparer.Ordinal);

    public void Add(string userId, string connectionId) =>
        _byUser.GetOrAdd(userId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal))
            .TryAdd(connectionId, 0);

    public void Remove(string userId, string connectionId)
    {
        if (!_byUser.TryGetValue(userId, out var connectionIds)) return;

        connectionIds.TryRemove(connectionId, out _);
        if (!connectionIds.IsEmpty) return;

        // Only drop the entry that is now empty, never one a new connection has just added to.
        _byUser.TryRemove(new KeyValuePair<string, ConcurrentDictionary<string, byte>>(userId, connectionIds));
    }

    /// <summary>
    /// A copy taken at one moment: enumerating a dictionary that a connect or disconnect is
    /// changing would either throw or silently skip a user mid-push.
    /// </summary>
    public IReadOnlyList<ConnectedUser> Snapshot() =>
        _byUser
            .Select(entry => new ConnectedUser(entry.Key, entry.Value.Keys.ToList()))
            .Where(entry => entry.ConnectionIds.Count > 0)
            .ToList();

    public sealed record ConnectedUser(string UserId, IReadOnlyList<string> ConnectionIds);
}
