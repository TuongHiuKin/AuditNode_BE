using System.Net;
using System.Text;
using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;

namespace AuditNode.API.IntegrationTests.Middleware;

/// <summary>
/// Proxies are frequently configured as a range, so the trusted-proxy list has to understand
/// CIDR entries as well as single addresses.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class TrustedProxyCidrTests(CidrTrustedProxyFactory factory)
    : IClassFixture<CidrTrustedProxyFactory>
{
    private const string CallerOne = "198.51.100.7";
    private const string CallerTwo = "198.51.100.8";
    private const string OutsideCallerOne = "198.51.100.9";
    private const string OutsideCallerTwo = "198.51.100.10";
    private const string OutsideRangePeer = "10.2.0.1";

    [Fact]
    public async Task Cidr_proxy_partitions_the_budget_by_forwarded_caller_address()
    {
        using var client = factory.CreatePlainHttpClient();

        (await LoginsAcceptedAsync(client, CallerOne, CidrTrustedProxyFactory.PeerInsideRange))
            .Should().Be(CidrTrustedProxyFactory.AuthPermitLimit);

        (await LoginStatusAsync(client, CallerOne, CidrTrustedProxyFactory.PeerInsideRange))
            .Should().Be(HttpStatusCode.TooManyRequests, "caller one has spent its budget");

        (await LoginStatusAsync(client, CallerTwo, CidrTrustedProxyFactory.PeerInsideRange))
            .Should().Be(HttpStatusCode.OK, "caller two behind the same range has its own budget");
    }

    /// <summary>
    /// The range is the whole allow-list: a peer outside it must not be able to speak for the
    /// caller.
    /// </summary>
    [Fact]
    public async Task Peer_outside_the_range_has_its_forwarded_caller_ignored()
    {
        using var client = factory.CreatePlainHttpClient();

        (await LoginsAcceptedAsync(client, OutsideCallerOne, OutsideRangePeer))
            .Should().Be(CidrTrustedProxyFactory.AuthPermitLimit);

        (await LoginStatusAsync(client, OutsideCallerTwo, OutsideRangePeer))
            .Should().Be(HttpStatusCode.TooManyRequests, "the forwarded address was not believed");
    }

    [Fact]
    public async Task Cidr_proxy_scheme_is_honoured()
    {
        using var client = factory.CreatePlainHttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/ready");
        request.Headers.Host = CidrTrustedProxyFactory.PublicHost;
        request.Headers.Add("X-Test-Remote-Ip", CidrTrustedProxyFactory.PeerInsideRange);
        request.Headers.Add("X-Forwarded-For", CallerOne);
        request.Headers.Add("X-Forwarded-Proto", "https");

        using var response = await client.SendAsync(request);

        response.Headers.Contains("Strict-Transport-Security")
            .Should().BeTrue("the peer is inside the configured range");
    }

    [Fact]
    public async Task Invalid_trusted_proxy_entry_stops_startup()
    {
        // Created here rather than by the class fixture, so the schema has to be current
        // before this host starts: startup refuses a database that is behind the code.
        await TestDatabase.MigrateAsync(TestDatabase.RequireConnectionString());

        using var invalid = new InvalidTrustedProxyFactory();

        var exception = Assert.Throws<InvalidOperationException>(() => invalid.CreateClient());

        exception.Message.Should().Contain("ReverseProxy:TrustedProxies")
            .And.Contain(InvalidTrustedProxyFactory.InvalidEntry);
    }

    private static async Task<int> LoginsAcceptedAsync(HttpClient client, string caller, string peer)
    {
        for (var accepted = 0; accepted <= CidrTrustedProxyFactory.AuthPermitLimit; accepted++)
        {
            if (await LoginStatusAsync(client, caller, peer) == HttpStatusCode.TooManyRequests)
                return accepted;
        }

        return CidrTrustedProxyFactory.AuthPermitLimit + 1;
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

/// <summary>A host whose trusted-proxy entry is neither an address nor a network.</summary>
public sealed class InvalidTrustedProxyFactory()
    : AuditNodeWebApplicationFactory(TestDatabase.RequireConnectionString())
{
    public const string InvalidEntry = "not-an-address";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ReverseProxy:TrustedProxies:0", InvalidEntry);
    }
}
