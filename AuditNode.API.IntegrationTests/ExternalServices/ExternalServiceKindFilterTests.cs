using System.Net;
using System.Net.Http.Headers;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.ExternalServices;

/// <summary>
/// The documented optional <c>kind</c> filter has to survive model binding and the
/// query pipeline, not only the service call.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class ExternalServiceKindFilterTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    [Fact]
    public async Task The_kind_query_parameter_filters_the_callers_list()
    {
        var ownerId = $"kind-owner-{Guid.NewGuid():N}";
        await SeedAsync(ownerId);

        using var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.CreateTokenAsync(ownerId));

        var unfiltered = await client.GetAsync("/api/v1/external-services");
        var filtered = await client.GetAsync("/api/v1/external-services?kind=saas");

        unfiltered.StatusCode.Should().Be(HttpStatusCode.OK);
        var unfilteredBody = await unfiltered.Content.ReadAsStringAsync();
        unfilteredBody.Should().Contain("Stripe payments").And.Contain("Legacy relay");

        filtered.StatusCode.Should().Be(HttpStatusCode.OK);
        var filteredBody = await filtered.Content.ReadAsStringAsync();
        filteredBody.Should().Contain("Stripe payments",
            "the lower-case query value must match the stored kind 'SaaS'");
        filteredBody.Should().NotContain("Legacy relay");
    }

    private async Task SeedAsync(string ownerId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.ExternalServices.AddRange(
            new ExternalService
            {
                Id = Guid.NewGuid(),
                OwnerUserId = ownerId,
                Name = "Stripe payments",
                Kind = "SaaS",
                Environment = "Production",
            },
            new ExternalService
            {
                Id = Guid.NewGuid(),
                OwnerUserId = ownerId,
                Name = "Legacy relay",
                Kind = "SMTP",
                Environment = "Production",
            });
        await database.SaveChangesAsync();
    }
}
