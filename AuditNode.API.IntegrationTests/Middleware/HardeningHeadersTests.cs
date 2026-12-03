using System.Net;
using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;

namespace AuditNode.API.IntegrationTests.Middleware;

/// <summary>
/// Response headers and the share-link lifetime are policy, so they are asserted through the
/// running host rather than by calling a helper.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class HardeningHeadersTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    /// <summary>
    /// The API answers JSON only. Without nosniff a browser may decide a response is HTML and run
    /// what it finds there, which turns a reflected value into script.
    /// </summary>
    [Fact]
    public async Task Api_responses_declare_nosniff()
    {
        using var client = factory.CreateHttpsClient();

        var response = await client.GetAsync("/health/ready");

        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle().Which.Should().Be("nosniff");
    }

    /// <summary>
    /// Every /api response is either scoped to the caller or gated by a share token. A shared cache
    /// holding one is a disclosure that outlives the request.
    /// </summary>
    [Fact]
    public async Task Api_responses_are_not_cacheable()
    {
        using var client = factory.CreateHttpsClient();

        var response = await client.GetAsync("/api/v1/servers");

        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task Responses_carry_a_correlation_id()
    {
        using var client = factory.CreateHttpsClient();

        var response = await client.GetAsync("/health/ready");

        response.Headers.Should().ContainKey("X-Correlation-ID");
    }

    [Fact]
    public async Task Responses_do_not_leak_the_referrer()
    {
        using var client = factory.CreateHttpsClient();

        var response = await client.GetAsync("/health/ready");

        response.Headers.GetValues("Referrer-Policy").Should().ContainSingle().Which.Should().Be("no-referrer");
    }
}
