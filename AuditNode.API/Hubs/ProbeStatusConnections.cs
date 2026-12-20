using System.Collections.Concurrent;

namespace AuditNode.API.Hubs;

/// <summary>
/// The open hub connections, grouped by the authenticated user that owns them and, inside one
/// user, by the session its token belonged to. A push needs the connection ids rather than the
/// user ids because the visibility rule is evaluated per push; the session grouping is what lets
/// one ended session be closed without touching the same user's other devices.
/// </summary>
public sealed class ProbeStatusConnections
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, OpenConnection>> _byUser =
        new(StringComparer.Ordinal);

    public void Add(string userId, Guid sessionId, string securityStamp, string connectionId, Action abort) =>
        _byUser.GetOrAdd(userId, _ => new ConcurrentDictionary<string, OpenConnection>(StringComparer.Ordinal))
            .TryAdd(connectionId, new OpenConnection(sessionId, securityStamp, abort));

    public void Remove(string userId, string connectionId)
    {
        if (!_byUser.TryGetValue(userId, out var connections)) return;

        connections.TryRemove(connectionId, out _);
        if (!connections.IsEmpty) return;

        // Only drop the entry that is now empty, never one a new connection has just added to.
        _byUser.TryRemove(new KeyValuePair<string, ConcurrentDictionary<string, OpenConnection>>(userId, connections));
    }

    /// <summary>
    /// A copy taken at one moment, one entry per live session: enumerating a dictionary that a
    /// connect or disconnect is changing would either throw or silently skip a user mid-push.
    /// </summary>
    public IReadOnlyList<ConnectedSession> Snapshot() =>
        _byUser
            .SelectMany(entry => entry.Value
                .GroupBy(connection => (connection.Value.SessionId, connection.Value.SecurityStamp))
                .Select(session => new ConnectedSession(
                    entry.Key,
                    session.Key.SessionId,
                    session.Key.SecurityStamp,
                    session.Select(connection => new ConnectedClient(connection.Key, connection.Value.Abort)).ToList())))
            .Where(session => session.Clients.Count > 0)
            .ToList();

    /// <summary>
    /// Closes every connection of one session. The hub cannot be reached from a publisher through
    /// <c>IHubContext</c>, so each connection keeps the abort action its <c>HubCallerContext</c>
    /// offered when it opened.
    /// </summary>
    public void Abort(ConnectedSession session)
    {
        foreach (var client in session.Clients) client.Abort();
    }

    public sealed record ConnectedSession(
        string UserId,
        Guid SessionId,
        string SecurityStamp,
        IReadOnlyList<ConnectedClient> Clients)
    {
        public IReadOnlyList<string> ConnectionIds { get; } =
            Clients.Select(client => client.ConnectionId).ToList();
    }

    public sealed record ConnectedClient(string ConnectionId, Action Abort);

    private sealed record OpenConnection(Guid SessionId, string SecurityStamp, Action Abort);
}
