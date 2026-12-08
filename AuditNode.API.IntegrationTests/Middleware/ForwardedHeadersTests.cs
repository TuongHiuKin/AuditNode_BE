using System.Net;
using System.Text;
using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;

namespace AuditNode.API.IntegrationTests.Middleware;

/// <summary>
/// The API sits behind a reverse proxy, so the peer address is the proxy rather than the caller.
/// Everything keyed on the address and the scheme has to read what a trusted proxy forwarded, and
/// must ignore the same headers from an untrusted peer.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ForwardedHeadersTests(ForwardedHeadersFactory factory)
    : IClassFixture<ForwardedHeadersFactory>
{
    private const string CallerOne = "198.51.100.7";
    private const string CallerTwo = "198.51.100.8";
    private const string UntrustedPeer = "10.1.0.9";

    /// <summary>
    /// The login budget is partitioned by caller address. Two callers arriving through the same
    /// trusted proxy must not share one budget, because the proxy address is not the caller.
    /// </summary>
    [Fact]
    public async Task Trusted_proxy_partitions_the_budget_by_forwarded_caller_address()
    {
        using var client = factory.CreatePlainHttpClient();

        (await LoginsAcceptedAsync(client, CallerOne, ForwardedHeadersFactory.TrustedProxy))
            .Should().Be(ForwardedHeadersFactory.AuthPermitLimit);

        (await LoginStatusAsync(client, CallerOne, ForwardedHeadersFactory.TrustedProxy))
            .Should().Be(HttpStatusCode.TooManyRequests, "caller one has spent its budget");

        (await LoginStatusAsync(client, CallerTwo, ForwardedHeadersFactory.TrustedProxy))
            .Should().Be(HttpStatusCode.OK, "caller two behind the same proxy has its own budget");
    }

    /// <summary>
    /// Only a configured proxy may speak for the caller. From any other peer the forwarded
    /// address is a claim the client invented, so it must not create a new budget.
    /// </summary>
    [Fact]
    public async Task Untrusted_peer_has_its_forwarded_caller_ignored()
    {
        using var client = factory.CreatePlainHttpClient();

        (await LoginsAcceptedAsync(client, CallerOne, UntrustedPeer))
            .Should().Be(ForwardedHeadersFactory.AuthPermitLimit);

        // A fresh claimed address changes nothing: the partition is still the peer.
        (await LoginStatusAsync(client, CallerTwo, UntrustedPeer))
            .Should().Be(HttpStatusCode.TooManyRequests, "the forwarded address was not believed");
    }

    /// <summary>
    /// The scheme is transport security, and HSTS is only sent for a request that is already
    /// https. The request is https only when a trusted proxy forwarded that scheme.
    /// </summary>
    [Fact]
    public async Task Trusted_proxy_scheme_is_honoured_and_untrusted_scheme_is_not()
    {
        using var client = factory.CreatePlainHttpClient();

        using var forwarded = HealthRequest(CallerOne, ForwardedHeadersFactory.TrustedProxy, "https");
        using var forwardedResponse = await client.SendAsync(forwarded);
        forwardedResponse.Headers.Contains("Strict-Transport-Security")
            .Should().BeTrue("a trusted proxy reported https");

        using var plain = HealthRequest(CallerOne, ForwardedHeadersFactory.TrustedProxy, "http");
        using var plainResponse = await client.SendAsync(plain);
        plainResponse.Headers.Contains("Strict-Transport-Security")
            .Should().BeFalse("the request arrived over plain http");

        using var spoofed = HealthRequest(CallerOne, UntrustedPeer, "https");
        using var spoofedResponse = await client.SendAsync(spoofed);
        spoofedResponse.Headers.Contains("Strict-Transport-Security")
            .Should().BeFalse("an untrusted peer reported https");
    }

    private static HttpRequestMessage HealthRequest(string caller, string peer, string scheme)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/health/ready");
        request.Headers.Host = ForwardedHeadersFactory.PublicHost;
        request.Headers.Add("X-Test-Remote-Ip", peer);
        request.Headers.Add("X-Forwarded-For", caller);
        request.Headers.Add("X-Forwarded-Proto", scheme);
        return request;
    }

    /// <summary>Sends logins until one is rejected, and reports how many were allowed.</summary>
    private static async Task<int> LoginsAcceptedAsync(HttpClient client, string caller, string peer)
    {
        for (var accepted = 0; accepted <= ForwardedHeadersFactory.AuthPermitLimit; accepted++)
        {
            if (await LoginStatusAsync(client, caller, peer) == HttpStatusCode.TooManyRequests)
                return accepted;
        }

        return ForwardedHeadersFactory.AuthPermitLimit + 1;
    }

    private static async Task<HttpStatusCode> LoginStatusAsync(HttpClient client, string caller, string peer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = new StringContent(
                "{\"username\":\"tester\",\"password\":\"valid-password\"}",
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("X-Test-Remote-Ip", peer);
        request.Headers.Add("X-Forwarded-For", caller);

        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
