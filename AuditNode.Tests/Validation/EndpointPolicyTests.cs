using AuditNode.Application.Validators;
using FluentAssertions;
using Xunit;

namespace AuditNode.Tests.Validation;

/// <summary>
/// An endpoint recorded in the catalog is rendered as a link. Whatever scheme it carries is a
/// scheme the browser will act on, so the accepted set is closed.
/// </summary>
public sealed class EndpointPolicyTests
{
    [Theory]
    [InlineData("api.stripe.com")]
    [InlineData("api.stripe.com:443")]
    [InlineData("10.0.0.5:8080")]
    [InlineData("https://api.stripe.com/v1")]
    [InlineData("http://internal.local")]
    [InlineData("tcp://cache.internal:6379")]
    [InlineData("grpc://events.internal:50051")]
    [InlineData("HTTPS://UPPER.example.test")]
    [InlineData(null)]
    [InlineData("")]
    public void Allowed_forms_pass(string? endpoint) =>
        EndpointPolicy.IsAllowed(endpoint).Should().BeTrue();

    /// <summary>
    /// A javascript: or data: endpoint becomes stored script the moment somebody clicks it. A bare
    /// host is accepted, but a colon that starts a scheme is not.
    ///
    /// `javascript:1;alert(1)` is the case that got through: the old check decided "is this a
    /// scheme?" by looking at the character after the colon and reading a digit as a port.
    /// </summary>
    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JavaScript:alert(1)")]
    [InlineData("javascript:1;alert(1)")]
    [InlineData("javascript:0;alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("data:text/html;base64,PHNjcmlwdD4=")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://files.example.test")]
    [InlineData("https://")]
    [InlineData("https://:8080")]
    [InlineData("http:///path")]
    [InlineData("api stripe com")]
    [InlineData("api.stripe.com\nHost: evil")]
    [InlineData("host:0")]
    [InlineData("host:70000")]
    [InlineData("host:abc")]
    [InlineData("host:80/extra")]
    [InlineData("https://ok.example/\"onclick=alert(1)")]
    [InlineData("https://ok.example/<script>")]
    public void Dangerous_or_malformed_forms_are_refused(string endpoint) =>
        EndpointPolicy.IsAllowed(endpoint).Should().BeFalse();

    [Theory]
    [InlineData("localhost")]
    [InlineData("localhost:8080")]
    [InlineData("internal_service:5432")]
    [InlineData("[2001:db8::1]")]
    [InlineData("[2001:db8::1]:8443")]
    [InlineData("https://api.stripe.com/v1/health?deep=true")]
    public void Ordinary_operational_forms_are_accepted(string endpoint) =>
        EndpointPolicy.IsAllowed(endpoint).Should().BeTrue();

    [Fact]
    public void The_refusal_names_the_accepted_schemes() =>
        EndpointPolicy.Describe().Should().Contain("http").And.Contain("https").And.Contain("grpc");
}
