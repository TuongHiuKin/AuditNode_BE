using System.Net;
using System.Net.Http.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;

namespace AuditNode.API.IntegrationTests.Validation;

/// <summary>
/// Invalid input has to come back as 400 or 404 with something the caller can act on. A 500 says
/// "we broke", and a bare 400 with no field detail forces the client to guess which input to fix.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class InputValidationTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    [Fact]
    public async Task Registering_with_a_weak_password_returns_400_naming_the_field()
    {
        using var client = factory.CreateHttpsClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            username = $"weak-{Guid.NewGuid():N}",
            email = $"weak-{Guid.NewGuid():N}@auditnode.test",
            password = "short",
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var problem = await response.Content.ReadFromJsonAsync<ProblemBody>();
        problem.Should().NotBeNull();
        // FluentValidation reports against the property name; the API serialises camelCase. Accept
        // either so the assertion is about "the field is named", not about serialiser casing.
        problem!.Errors.Keys.Select(key => key.ToLowerInvariant()).Should().Contain("password",
            "the caller needs to know which field the policy refused, not just that it failed");
    }

    [Fact]
    public async Task Registering_with_an_over_long_username_returns_400()
    {
        using var client = factory.CreateHttpsClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            username = new string('a', 400),
            email = $"long-{Guid.NewGuid():N}@auditnode.test",
            password = "LongEnough!Pass1",
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_over_long_hostname_is_refused_before_it_reaches_the_database()
    {
        var subject = $"limits-{Guid.NewGuid():N}";
        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", await factory.CreateTokenAsync(subject));

        var datacenters = await client.GetAsync("/api/v1/datacenters");
        datacenters.StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PostAsJsonAsync("/api/v1/servers", new
        {
            hostname = new string('h', 400),
            ipAddress = "10.99.0.1",
            osType = "Linux",
            environment = "Development",
            datacenter = "does-not-matter",
            status = "Active",
            labels = Array.Empty<object>(),
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private sealed class ProblemBody
    {
        public Dictionary<string, string[]> Errors { get; set; } = new();
    }
}
