using Xunit;
using AuditNode.Infrastructure.Runtime;
using FluentAssertions;

namespace AuditNode.Tests.Runtime;

/// <summary>
/// The prober's settings decide which addresses the API is allowed to contact, so a value the
/// prober cannot use has to stop startup rather than be silently ignored.
/// </summary>
public sealed class RuntimeProbeOptionsTests
{
    [Fact]
    public void Defaults_match_the_plan_and_validate_clean()
    {
        var options = new RuntimeProbeOptions();

        options.AllowedRanges.Should().BeEmpty("probing stays off until an administrator lists ranges");
        options.RunProber.Should().BeTrue("a single-instance deployment must not need the setting");
        options.IntervalSeconds.Should().Be(30);
        options.TimeoutSeconds.Should().Be(3);
        options.MaxParallel.Should().Be(20);
        options.HistoryHours.Should().Be(24);
        options.Validate().Should().BeEmpty();
        new RuntimeProbeOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("10.1.0.0/24")]
    [InlineData("172.18.0.0/16")]
    [InlineData("10.0.0.5")]
    [InlineData("::1")]
    [InlineData("2001:db8::/32")]
    [InlineData("10.1.0.1/24")]
    /// <summary>
    /// An address with a prefix is accepted and read as its network (10.1.0.1/24 is
    /// 10.1.0.0/24), which is what an operator means when they type a host inside a range.
    /// </summary>
    public void Addresses_and_networks_are_accepted(string range)
    {
        var options = new RuntimeProbeOptions { AllowedRanges = [range] };

        options.Validate().Should().BeEmpty();
    }

    [Theory]
    [InlineData("lab-network")]
    [InlineData("10.0.0.300")]
    public void Unusable_ranges_are_reported_with_the_offending_value(string range)
    {
        var options = new RuntimeProbeOptions { AllowedRanges = [range] };

        options.Validate().Should().ContainSingle().Which.Should().Contain(range);
    }

    [Fact]
    public void An_empty_entry_is_reported()
    {
        var options = new RuntimeProbeOptions { AllowedRanges = ["  "] };

        options.Validate().Should().ContainSingle().Which.Should().Contain("AllowedRanges");
    }

    [Fact]
    public void A_non_positive_interval_is_refused()
    {
        var options = new RuntimeProbeOptions { IntervalSeconds = 0 };

        options.Validate().Should().ContainSingle().Which.Should().Contain("IntervalSeconds");
    }

    [Fact]
    public void A_non_positive_timeout_is_refused()
    {
        var options = new RuntimeProbeOptions { TimeoutSeconds = -1 };

        options.Validate().Should().ContainSingle().Which.Should().Contain("TimeoutSeconds");
    }

    [Fact]
    public void A_non_positive_parallelism_is_refused()
    {
        var options = new RuntimeProbeOptions { MaxParallel = 0 };

        options.Validate().Should().ContainSingle().Which.Should().Contain("MaxParallel");
    }

    [Fact]
    public void A_non_positive_history_window_is_refused()
    {
        var options = new RuntimeProbeOptions { HistoryHours = 0 };

        options.Validate().Should().ContainSingle().Which.Should().Contain("HistoryHours");
    }

    [Fact]
    public void The_validator_reports_every_offending_setting_at_once()
    {
        var options = new RuntimeProbeOptions
        {
            AllowedRanges = ["nowhere"], IntervalSeconds = 0, MaxParallel = 0,
        };

        var result = new RuntimeProbeOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.Failures.Should().HaveCount(3);
    }
}
