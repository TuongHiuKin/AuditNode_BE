using System.Collections.Concurrent;

namespace AuditNode.Infrastructure.Security;

/// <summary>
/// Throttles failed sign-in attempts per (client address, username) pair.
///
/// ASP.NET Identity locks the account instead, which has two problems the owner of a shared
/// account feels directly: anyone who can guess a username can lock its real user out of their own
/// account by failing ten times on purpose, and a user who mistypes their password at the office is
/// then also blocked from their phone. Counting the pair means an attacker burns only their own
/// attempts, and the legitimate user arriving from another network is unaffected.
///
/// The delay grows with the failure count rather than switching to a flat refusal: a person
/// mistyping twice sees nothing, and a script sees the cost of each guess rise. A flat window also
/// means the attacker learns exactly when to come back.
///
/// State is held in memory, so a restart clears it and each instance counts separately. That is the
/// right trade: the point is to slow one attacker down, and a distributed attacker is not stopped
/// by an in-process counter either way. Putting it in the database would add a write to every
/// failed sign-in; the edge rate limiter in Program.cs covers the flood case.
///
/// Entries are swept periodically. A dictionary keyed by attacker-supplied names grows without
/// bound otherwise — one request per invented username is enough — and the sweep is what keeps a
/// long-running process flat.
/// </summary>
public sealed class SignInThrottle(TimeProvider timeProvider)
{
    /// <summary>Attempts allowed at no cost before any delay applies.</summary>
    public const int FreeAttempts = 10;

    /// <summary>
    /// How long an entry is kept after its last failure. Long enough to cover the largest delay
    /// this class hands out, so a throttled pair cannot outlive its own record.
    /// </summary>
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Upper bound on the delay. Fifteen minutes is long enough to make guessing pointless and
    /// short enough that a genuinely locked-out user is not stranded for a day.
    /// </summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(15);

    /// <summary>Entries swept per call, so the sweep itself cannot become the cost.</summary>
    private const int SweepBatch = 256;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _sinceSweep;

    /// <summary>
    /// Records one failed attempt and returns how long the pair must wait, or null while it is
    /// still free. The caller has already refused the password; this only decides when the next
    /// attempt is worth spending.
    /// </summary>
    public TimeSpan? RegisterFailure(string? clientAddress, string username)
    {
        var key = Key(clientAddress, username);
        var now = timeProvider.GetUtcNow();

        var entry = _entries.AddOrUpdate(
            key,
            _ => new Entry(1, now),
            (_, existing) => existing with { Attempts = existing.Attempts + 1, LastSeen = now });

        SweepOccasionally(now);

        return DelayFor(entry.Attempts);
    }

    /// <summary>
    /// How long this pair must wait right now. Checked before the password is verified, so a
    /// throttled caller cannot keep spending the server's hashing work.
    /// </summary>
    public TimeSpan? RetryAfter(string? clientAddress, string username)
    {
        if (!_entries.TryGetValue(Key(clientAddress, username), out var entry)) return null;

        var delay = DelayFor(entry.Attempts);
        if (delay is null) return null;

        // The delay is measured from the last failure, so it moves forward as the attacker keeps
        // trying rather than expiring on a fixed schedule they can read off the response.
        var remaining = delay.Value - (timeProvider.GetUtcNow() - entry.LastSeen);
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    /// <summary>A successful sign-in clears the pair; the user proved who they are.</summary>
    public void RegisterSuccess(string? clientAddress, string username) =>
        _entries.TryRemove(Key(clientAddress, username), out _);

    /// <summary>
    /// Doubles the wait for every failure past the free allowance: 1s, 2s, 4s … capped. Doubling
    /// is what makes a large number of guesses impractical without ever locking the account.
    /// </summary>
    private static TimeSpan? DelayFor(int attempts)
    {
        var excess = attempts - FreeAttempts;
        if (excess <= 0) return null;

        var seconds = Math.Pow(2, Math.Min(excess - 1, 20));
        var delay = TimeSpan.FromSeconds(seconds);
        return delay < MaxDelay ? delay : MaxDelay;
    }

    /// <summary>
    /// Drops entries nobody has touched for longer than the retention window. Runs on a fraction of
    /// calls rather than a timer: no background thread to own, and the work is proportional to
    /// traffic instead of to wall-clock time.
    /// </summary>
    private void SweepOccasionally(DateTimeOffset now)
    {
        if (Interlocked.Increment(ref _sinceSweep) % SweepBatch != 0) return;

        var cutoff = now - Retention;
        foreach (var pair in _entries)
        {
            if (pair.Value.LastSeen > cutoff) continue;
            // Only remove the entry that was observed as stale; a concurrent failure may have
            // refreshed it, and dropping that would hand the attacker a fresh budget.
            _entries.TryRemove(new KeyValuePair<string, Entry>(pair.Key, pair.Value));
        }
    }

    private static string Key(string? clientAddress, string username) =>
        $"{clientAddress ?? "unknown"}\u001f{username.ToLowerInvariant()}";

    private sealed record Entry(int Attempts, DateTimeOffset LastSeen);
}
