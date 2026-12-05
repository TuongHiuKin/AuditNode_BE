using AuditNode.Infrastructure.Security;
using FluentAssertions;
using Xunit;

namespace AuditNode.Tests.Security;

/// <summary>
/// Throttling is per (address, username). The property that matters is asymmetric: an attacker
/// must not be able to spend the real user's attempts, and the real user must not inherit the
/// attacker's.
///
/// The delay grows rather than flipping to a flat refusal, so a mistyped password costs nothing
/// and repeated guessing gets steadily more expensive.
/// </summary>
public sealed class SignInThrottleTests
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static (SignInThrottle Throttle, Clock Clock) Build()
    {
        var clock = new Clock();
        return (new SignInThrottle(clock), clock);
    }

    [Fact]
    public void Attempts_within_the_free_allowance_cost_nothing()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice").Should().BeNull();

        throttle.RetryAfter("10.0.0.1", "alice").Should().BeNull();
    }

    [Fact]
    public void The_first_attempt_past_the_allowance_waits_one_second()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice");

        throttle.RegisterFailure("10.0.0.1", "alice").Should().Be(TimeSpan.FromSeconds(1));
        throttle.RetryAfter("10.0.0.1", "alice").Should().Be(TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Doubling is what makes a large number of guesses impractical. A flat window would just tell
    /// the attacker when to come back.
    /// </summary>
    [Fact]
    public void The_wait_doubles_with_each_further_failure_and_is_capped()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice");

        var delays = new List<TimeSpan>();
        for (var attempt = 0; attempt < 12; attempt++)
            delays.Add(throttle.RegisterFailure("10.0.0.1", "alice")!.Value);

        delays.Take(4).Should().Equal(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(8));

        delays.Should().OnlyContain(delay => delay <= SignInThrottle.MaxDelay);
        delays.Last().Should().Be(SignInThrottle.MaxDelay);
    }

    /// <summary>
    /// The whole reason for keying on the pair: a stranger failing repeatedly must not lock the
    /// real user out of their own account.
    /// </summary>
    [Fact]
    public void A_different_address_is_unaffected_by_another_address_burning_attempts()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts + 1; attempt++)
            throttle.RegisterFailure("203.0.113.9", "alice");

        throttle.RetryAfter("203.0.113.9", "alice").Should().NotBeNull();
        throttle.RetryAfter("198.51.100.4", "alice").Should().BeNull(
            "the legitimate user signing in from their own network must not be blocked");
    }

    [Fact]
    public void A_different_username_is_unaffected()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts + 1; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice");

        throttle.RetryAfter("10.0.0.1", "bob").Should().BeNull();
    }

    [Fact]
    public void Usernames_are_compared_without_regard_to_case()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts + 1; attempt++)
            throttle.RegisterFailure("10.0.0.1", "Alice");

        throttle.RetryAfter("10.0.0.1", "alice").Should().NotBeNull(
            "changing the case of a username must not reset the counter");
    }

    [Fact]
    public void The_delay_lifts_once_it_has_elapsed()
    {
        var (throttle, clock) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts + 1; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice");
        throttle.RetryAfter("10.0.0.1", "alice").Should().Be(TimeSpan.FromSeconds(1));

        clock.Advance(TimeSpan.FromSeconds(1));

        throttle.RetryAfter("10.0.0.1", "alice").Should().BeNull();
    }

    /// <summary>
    /// The delay is measured from the most recent failure, so continuing to try pushes it forward
    /// instead of letting it expire on a fixed schedule.
    /// </summary>
    [Fact]
    public void Another_failure_restarts_the_wait()
    {
        var (throttle, clock) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts + 1; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice");

        clock.Advance(TimeSpan.FromMilliseconds(900));
        // A second failure just before the first wait expires, with the next delay (2s) applied.
        throttle.RegisterFailure("10.0.0.1", "alice").Should().Be(TimeSpan.FromSeconds(2));

        throttle.RetryAfter("10.0.0.1", "alice").Should().Be(TimeSpan.FromSeconds(2),
            "the wait runs from the latest attempt, not the first one in the burst");
    }

    [Fact]
    public void A_successful_sign_in_clears_the_counter()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice");

        throttle.RegisterSuccess("10.0.0.1", "alice");

        // The slate is clean: a full set of failures is free again.
        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice").Should().BeNull();
    }

    [Fact]
    public void A_missing_address_still_throttles()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.FreeAttempts + 1; attempt++)
            throttle.RegisterFailure(null, "alice");

        throttle.RetryAfter(null, "alice").Should().NotBeNull(
            "an unknown address must not be a way to bypass the limit entirely");
    }

    /// <summary>
    /// One request per invented username would otherwise grow the dictionary without bound. The
    /// sweep has to drop entries nobody has touched, and it must do so without a background timer.
    /// </summary>
    [Fact]
    public void Old_entries_are_swept_instead_of_accumulating_forever()
    {
        var (throttle, clock) = Build();

        // Enough distinct usernames to pass the sweep interval more than once.
        for (var index = 0; index < 1_000; index++)
            throttle.RegisterFailure("10.0.0.1", $"throwaway-{index}");

        clock.Advance(SignInThrottle.Retention + TimeSpan.FromMinutes(1));

        // Further traffic triggers the sweep; the stale entries must not answer any more.
        for (var index = 0; index < 1_000; index++)
            throttle.RegisterFailure("10.0.0.1", $"later-{index}");

        throttle.RetryAfter("10.0.0.1", "throwaway-0").Should().BeNull(
            "a stale entry must not survive the retention window");
    }
}
