using System.Net;
using System.Net.Http.Headers;
using AuditNode.API.IntegrationTests.Fixtures;
using FluentAssertions;

namespace AuditNode.API.IntegrationTests.Middleware;

/// <summary>
/// The import budget belongs to an account, not to an address. Two people working from one
/// office share an address, so an address-keyed budget would let one of them spend the other's.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class PerUserImportLimitTests(SharedAddressFactory factory)
    : IClassFixture<SharedAddressFactory>
{
    private const int ImportPermitLimit = 5;

    [Fact]
    public async Task Two_callers_behind_one_address_have_separate_import_budgets()
    {
        var first = await factory.CreateTokenAsync($"limit-first-{Guid.NewGuid():N}");
        var second = await factory.CreateTokenAsync($"limit-second-{Guid.NewGuid():N}");

        using var firstClient = Client(first);
        using var secondClient = Client(second);

        // The second caller imports once while the first still has its whole budget. If the
        // partition were the address, this request would already be sharing it.
        (await ImportStatusAsync(secondClient)).Should().NotBe(HttpStatusCode.TooManyRequests,
            "the second caller has spent nothing of its own budget");

        for (var attempt = 0; attempt < ImportPermitLimit; attempt++)
        {
            (await ImportStatusAsync(firstClient)).Should().NotBe(HttpStatusCode.TooManyRequests,
                $"attempt {attempt + 1} is within the first caller's own budget");
        }

        // The first caller is now exhausted.
        (await ImportStatusAsync(firstClient)).Should().Be(HttpStatusCode.TooManyRequests);

        // The second caller, on the same address, is not.
        (await ImportStatusAsync(secondClient)).Should().NotBe(HttpStatusCode.TooManyRequests,
            "the second caller still has its own budget");
    }

    private HttpClient Client(string token)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<HttpStatusCode> ImportStatusAsync(HttpClient client)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent([0x50, 0x4B, 0x03, 0x04]);
        file.Headers.ContentType = new MediaTypeHeaderValue(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        content.Add(file, "file", "inventory.xlsx");

        using var response = await client.PostAsync("/api/v1/inventory/import", content);
        return response.StatusCode;
    }
}
