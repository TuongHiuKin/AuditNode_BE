using FluentAssertions;
using Xunit;
using AuditNode.Infrastructure.Security;

namespace AuditNode.Tests.Security;

/// <summary>
/// Throttling is per (address, username). The property that matters is asymmetric: an attacker
/// must not be able to spend the real user's attempts, and the real user must not inherit the
/// attacker's.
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
    public void Attempts_under_the_limit_are_allowed()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.MaxAttempts; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice").Should().BeNull();

        throttle.RetryAfter("10.0.0.1", "alice").Should().BeNull();
    }

    [Fact]
    public void The_attempt_after_the_limit_reports_when_to_come_back()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.MaxAttempts; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice");

        throttle.RegisterFailure("10.0.0.1", "alice").Should().NotBeNull();
        throttle.RetryAfter("10.0.0.1", "alice").Should().Be(SignInThrottle.Window);
    }

    /// <summary>
    /// The whole reason for keying on the pair: a stranger failing repeatedly must not lock the
    /// real user out of their own account.
    /// </summary>
    [Fact]
    public void A_different_address_is_unaffected_by_another_address_burning_attempts()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.MaxAttempts + 1; attempt++)
            throttle.RegisterFailure("203.0.113.9", "alice");

        throttle.RetryAfter("203.0.113.9", "alice").Should().NotBeNull();
        throttle.RetryAfter("198.51.100.4", "alice").Should().BeNull(
            "the legitimate user signing in from their own network must not be blocked");
    }

    [Fact]
    public void A_different_username_is_unaffected()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.MaxAttempts + 1; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice");

        throttle.RetryAfter("10.0.0.1", "bob").Should().BeNull();
    }

    [Fact]
    public void Usernames_are_compared_without_regard_to_case()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.MaxAttempts + 1; attempt++)
            throttle.RegisterFailure("10.0.0.1", "Alice");

        throttle.RetryAfter("10.0.0.1", "alice").Should().NotBeNull(
            "changing the case of a username must not reset the counter");
    }

    [Fact]
    public void The_window_expires_and_the_pair_may_try_again()
    {
        var (throttle, clock) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.MaxAttempts + 1; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice");
        throttle.RetryAfter("10.0.0.1", "alice").Should().NotBeNull();

        clock.Advance(SignInThrottle.Window);

        throttle.RetryAfter("10.0.0.1", "alice").Should().BeNull();
    }

    [Fact]
    public void A_successful_sign_in_clears_the_counter()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.MaxAttempts; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice");

        throttle.RegisterSuccess("10.0.0.1", "alice");

        // The slate is clean: a full set of failures is allowed again before the pair is refused.
        for (var attempt = 1; attempt <= SignInThrottle.MaxAttempts; attempt++)
            throttle.RegisterFailure("10.0.0.1", "alice").Should().BeNull();
    }

    [Fact]
    public void A_missing_address_still_throttles()
    {
        var (throttle, _) = Build();

        for (var attempt = 1; attempt <= SignInThrottle.MaxAttempts + 1; attempt++)
            throttle.RegisterFailure(null, "alice");

        throttle.RetryAfter(null, "alice").Should().NotBeNull(
            "an unknown address must not be a way to bypass the limit entirely");
    }
}
