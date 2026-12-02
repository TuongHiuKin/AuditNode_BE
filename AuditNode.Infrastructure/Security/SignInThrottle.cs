using System.Collections.Concurrent;

namespace AuditNode.Infrastructure.Security;

/// <summary>
/// Throttles failed sign-in attempts per (client address, username) pair.
///
/// ASP.NET Identity locks the account instead, which has two problems the owner of a shared
/// account feels directly: anyone who can guess a username can lock its real user out of their
/// own account by failing ten times on purpose, and a user who mistypes their password at the
/// office is then also blocked from their phone.
///
/// Counting the pair means an attacker burns only their own attempts. The legitimate user signing
/// in from another address is unaffected, and getting the password right from a new network works
/// immediately.
///
/// State is held in memory, so a restart clears it and an instance counted separately. That is the
/// correct trade here: the point is to slow a single attacker down, and a distributed attacker is
/// not stopped by an in-process counter either way. Putting this in the database would add a write
/// to every failed sign-in; the edge rate limiter in Program.cs already covers the flood case.
/// </summary>
public sealed class SignInThrottle(TimeProvider timeProvider)
{
    /// <summary>Attempts allowed inside the window before the pair is refused.</summary>
    public const int MaxAttempts = 10;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Records one failed attempt. Returns the moment the pair may try again, or null while it is
    /// still allowed — a caller that is already throttled gets the retry time so the response can
    /// say when to come back.
    /// </summary>
    public TimeSpan? RegisterFailure(string? clientAddress, string username)
    {
        var key = Key(clientAddress, username);
        var now = timeProvider.GetUtcNow();

        var entry = _entries.AddOrUpdate(
            key,
            _ => new Entry(1, now),
            (_, existing) => existing.WindowStart + Window <= now
                ? new Entry(1, now)
                : existing with { Attempts = existing.Attempts + 1 });

        return entry.Attempts > MaxAttempts
            ? entry.WindowStart + Window - now
            : null;
    }

    /// <summary>
    /// Whether this pair is currently refused. Checked before the password is verified so a
    /// throttled attacker cannot keep spending the server's hashing work.
    /// </summary>
    public TimeSpan? RetryAfter(string? clientAddress, string username)
    {
        if (!_entries.TryGetValue(Key(clientAddress, username), out var entry)) return null;

        var now = timeProvider.GetUtcNow();
        if (entry.WindowStart + Window <= now) return null;

        return entry.Attempts > MaxAttempts
            ? entry.WindowStart + Window - now
            : null;
    }

    /// <summary>A successful sign-in clears the pair; the user proved who they are.</summary>
    public void RegisterSuccess(string? clientAddress, string username) =>
        _entries.TryRemove(Key(clientAddress, username), out _);

    private static string Key(string? clientAddress, string username) =>
        $"{clientAddress ?? "unknown"}\u001f{username.ToLowerInvariant()}";

    private sealed record Entry(int Attempts, DateTimeOffset WindowStart);
}
