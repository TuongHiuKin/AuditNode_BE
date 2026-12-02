using AuditNode.Infrastructure.Identity;
using FluentAssertions;
using Xunit;

namespace AuditNode.Tests.Identity;

/// <summary>
/// A signing key that is long enough but predictable is worse than a short one: it passes
/// validation, so nothing warns the operator, while every deployment that copied the template
/// shares the same secret.
/// </summary>
public sealed class IdentityRuntimeOptionsTests
{
    private static IdentityRuntimeOptions WithKey(string? key) => new()
    {
        Issuer = "AuditNode",
        Audience = "auditnode-api",
        SigningKey = key,
    };

    [Fact]
    public void A_32_byte_random_key_is_accepted()
    {
        WithKey("kJ8fQ2mZ9pXv4nR7tL6wB3cY5hD1sG0a").IsValid().Should().BeTrue();
    }

    [Theory]
    [InlineData("replace-with-a-random-secret-of-at-least-32-bytes")]
    [InlineData("REPLACE-with-a-random-secret-of-at-least-32-bytes")]
    [InlineData("please-replace-this-with-a-random-secret-value")]
    public void A_template_placeholder_is_refused(string key)
    {
        WithKey(key).IsValid().Should().BeFalse(
            "the shipped placeholder is public, so every deployment that kept it shares a key");
    }

    [Theory]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("1111111111111111111111111111111111111")]
    public void A_single_repeated_character_is_refused(string key)
    {
        WithKey(key).IsValid().Should().BeFalse("one distinct character carries no entropy");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_key_is_refused(string? key)
    {
        WithKey(key).IsValid().Should().BeFalse();
    }

    [Fact]
    public void A_short_key_is_refused_even_when_it_looks_random()
    {
        WithKey("kJ8fQ2mZ9pXv4nR7tL6wB3cY5hD1sG0").IsValid().Should().BeFalse();
    }

    [Fact]
    public void A_blank_issuer_or_audience_is_refused()
    {
        new IdentityRuntimeOptions
        {
            Issuer = " ", Audience = "auditnode-api",
            SigningKey = "kJ8fQ2mZ9pXv4nR7tL6wB3cY5hD1sG0a",
        }.IsValid().Should().BeFalse();

        new IdentityRuntimeOptions
        {
            Issuer = "AuditNode", Audience = "",
            SigningKey = "kJ8fQ2mZ9pXv4nR7tL6wB3cY5hD1sG0a",
        }.IsValid().Should().BeFalse();
    }

    [Fact]
    public void Acceptability_is_answerable_without_constructing_the_options()
    {
        // Startup validation and the token issuer both need this question answered, and they do
        // not always hold an options instance.
        IdentityRuntimeOptions.IsAcceptableSigningKey("kJ8fQ2mZ9pXv4nR7tL6wB3cY5hD1sG0a").Should().BeTrue();
        IdentityRuntimeOptions.IsAcceptableSigningKey("replace-me-replace-me-replace-me-xx").Should().BeFalse();
    }
}
