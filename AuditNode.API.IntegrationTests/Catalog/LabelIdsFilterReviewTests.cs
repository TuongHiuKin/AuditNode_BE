using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AuditNode.API.IntegrationTests.Catalog;

/// <summary>
/// BE-157, the points the RED review asked to pin on top of the approved cases: an empty guid
/// counts as an empty id and answers with Problem Details, the shared view gates labelIds on
/// granted labels in search and on the map too, and the limit of 20 counts the ids as sent,
/// before repeated ones are removed.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class LabelIdsFilterReviewTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    [Theory]
    [InlineData("/api/v1/servers?view=mine")]
    [InlineData("/api/v1/applications?view=mine")]
    [InlineData("/api/v1/search?q=needle&view=mine")]
    [InlineData("/api/v1/topology/map")]
    public async Task An_empty_guid_label_id_is_rejected_with_problem_details(string path)
    {
        using var client = await ClientAsync(NewUser("labelids-empty-guid"));

        var response = await client.GetAsync(WithQuery(path, $"labelIds={Guid.Empty}"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "an empty id is not a label id");
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("status").GetInt32().Should().Be(400);
        document.RootElement.GetProperty("title").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task An_empty_guid_beside_a_valid_label_id_is_rejected()
    {
        using var client = await ClientAsync(NewUser("labelids-empty-guid-mixed"));

        var response = await client.GetAsync(
            $"/api/v1/servers?view=mine&labelIds={Guid.NewGuid()}&labelIds={Guid.Empty}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "every id in the list must be a real id");
    }

    [Fact]
    public async Task Shared_view_search_label_ids_only_match_labels_shared_with_the_caller()
    {
        var ownerId = NewUser("labelids-review-search-owner");
        var readerId = NewUser("labelids-review-search-reader");
        Guid env = default, tier = default;
        await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "prod");
            var datacenter = catalog.Datacenter("review-search-dc");
            catalog.Server("reviewneedle-server", datacenter, "Prod", env);
            catalog.Server("reviewneedle-tier", datacenter, "Prod", env, tier);
            catalog.Grant(env, readerId);
        });
        using var client = await ClientAsync(readerId);

        var unfiltered = await SearchLabelsAsync(
            await client.GetAsync("/api/v1/search?q=reviewneedle&view=shared&limit=100"));
        unfiltered.Should().BeEquivalentTo(
            new[] { "SERVER:reviewneedle-server", "SERVER:reviewneedle-tier" },
            "control: the granted label keeps both servers visible in the shared view");

        var shared = await SearchLabelsAsync(
            await client.GetAsync($"/api/v1/search?q=reviewneedle&view=shared&limit=100&labelIds={env}"));
        shared.Should().BeEquivalentTo(new[] { "SERVER:reviewneedle-server", "SERVER:reviewneedle-tier" });

        var notShared = await SearchLabelsAsync(
            await client.GetAsync($"/api/v1/search?q=reviewneedle&view=shared&limit=100&labelIds={tier}"));
        notShared.Should().BeEmpty(
            "a label the caller was not given matches nothing, the same as an id that does not exist");

        var unknown = await SearchLabelsAsync(
            await client.GetAsync($"/api/v1/search?q=reviewneedle&view=shared&limit=100&labelIds={Guid.NewGuid()}"));
        unknown.Should().BeEmpty();
    }

    [Fact]
    public async Task Map_as_a_granted_caller_filters_by_label_ids_the_way_the_labels_parameter_does()
    {
        var ownerId = NewUser("labelids-review-map-owner");
        var readerId = NewUser("labelids-review-map-reader");
        Guid env = default, tier = default;
        await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "prod");
            var datacenter = catalog.Datacenter("review-map-dc");
            catalog.Server("map-a-env", datacenter, "Prod", env);
            catalog.Server("map-b-both", datacenter, "Prod", env, tier);
            catalog.Server("map-c-tier", datacenter, "Prod", tier);
            catalog.Grant(env, readerId);
        });
        using var client = await ClientAsync(readerId);
        var scope = $"ownerUserId={ownerId}";

        var unfiltered = await MapHostnamesAsync(await client.GetAsync($"/api/v1/topology/map?{scope}"));
        unfiltered.Should().BeEquivalentTo(
            new[] { "map-a-env", "map-b-both" },
            "control: the grant on env keeps the servers carrying it readable and hides map-c-tier");

        var byLabels = await MapHostnamesAsync(await client.GetAsync($"/api/v1/topology/map?{scope}&labels=env:prod"));
        byLabels.Should().BeEquivalentTo(new[] { "map-a-env", "map-b-both" });

        var byGrantedId = await MapHostnamesAsync(await client.GetAsync($"/api/v1/topology/map?{scope}&labelIds={env}"));
        byGrantedId.Should().BeEquivalentTo(byLabels, "the granted id selects the same servers as the labels parameter");

        var byUngrantedId = await MapHostnamesAsync(await client.GetAsync($"/api/v1/topology/map?{scope}&labelIds={tier}"));
        byUngrantedId.Should().BeEmpty(
            "only the labels shared with the caller take part, as for labelKey in the lists");

        var byUnknownId = await MapHostnamesAsync(
            await client.GetAsync($"/api/v1/topology/map?{scope}&labelIds={Guid.NewGuid()}"));
        byUnknownId.Should().BeEmpty("an unknown id and an ungranted one give the same answer");
    }

    [Fact]
    public async Task The_twenty_limit_counts_the_ids_as_sent_before_repeated_ones_are_removed()
    {
        var ownerId = NewUser("labelids-review-limit");
        Guid tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            tier = catalog.Label("tier", "web");
            var datacenter = catalog.Datacenter("review-limit-dc");
            catalog.Server("limit-a-off", datacenter, "Prod");
            catalog.Server("limit-b-on", datacenter, "Prod", tier);
        });
        using var client = await ClientAsync(seed.OwnerId);

        var twenty = string.Join("&", Enumerable.Repeat($"labelIds={tier}", 20));
        var accepted = await PageAsync(await client.GetAsync($"/api/v1/servers?view=mine&limit=100&{twenty}"));
        accepted.Texts("hostname").Should().Equal(
            new[] { "limit-b-on" }, "twenty values are accepted and the repeated id still filters");

        var twentyOne = string.Join("&", Enumerable.Repeat($"labelIds={tier}", 21));
        var rejected = await client.GetAsync($"/api/v1/servers?view=mine&limit=100&{twentyOne}");
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the limit counts the ids as sent, before repeated ones are removed");
    }

    private static string NewUser(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private async Task<HttpClient> ClientAsync(string userId)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.CreateTokenAsync(userId));
        return client;
    }

    private static string WithQuery(string path, string query) =>
        $"{path}{(path.Contains('?') ? "&" : "?")}{query}";

    private static async Task<Page> PageAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        var items = root.GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToList();
        return new Page(items);
    }

    private static async Task<IReadOnlyList<string>> MapHostnamesAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("servers").EnumerateArray()
            .Select(server => server.GetProperty("hostname").GetString()!)
            .ToList();
    }

    private static async Task<IReadOnlyList<string>> SearchLabelsAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => $"{item.GetProperty("type").GetString()}:{item.GetProperty("title").GetString()}")
            .ToList();
    }

    private sealed record Page(IReadOnlyList<JsonElement> Items)
    {
        public IReadOnlyList<string> Texts(string property) =>
            Items.Select(item => item.GetProperty(property).GetString()!).ToList();
    }

    private async Task<Seed> SeedAsync(string ownerId, Action<Seed> build)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var seed = new Seed(scope.ServiceProvider.GetRequiredService<AuditDbContext>(), ownerId);
        build(seed);
        await seed.SaveChangesAsync();
        return seed;
    }

    /// <summary>Adds catalog rows for one owner; label ids are handed back through the build action.</summary>
    private sealed class Seed(AuditDbContext database, string ownerId)
    {
        private int _nextIp;

        public string OwnerId => ownerId;

        public Guid Label(string key, string value)
        {
            var label = new Label
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerId, Key = key, Value = value, Kind = LabelKinds.Business
            };
            database.Labels.Add(label);
            return label.Id;
        }

        public Guid Datacenter(string name)
        {
            var datacenter = new Datacenter
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerId, Name = name, Location = "test"
            };
            database.Datacenters.Add(datacenter);
            return datacenter.Id;
        }

        public Guid Server(string hostname, Guid datacenterId, string environment, params Guid[] labelIds)
        {
            var ordinal = ++_nextIp;
            var server = new Server
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerId, DatacenterId = datacenterId,
                Hostname = hostname, IpAddress = $"10.158.{ordinal / 254}.{(ordinal % 254) + 1}",
                OsType = "Linux", Environment = environment, Status = "Online"
            };
            database.Servers.Add(server);
            foreach (var labelId in labelIds)
                database.ServerLabels.Add(new ServerLabel
                {
                    ServerId = server.Id, LabelId = labelId, OwnerUserId = ownerId
                });
            return server.Id;
        }

        public Guid Grant(Guid labelId, string granteeUserId)
        {
            var grant = new LabelGrant
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerId, LabelId = labelId, GranteeUserId = granteeUserId,
                Permission = LabelGrantPermissions.Viewer, CreatedByUserId = ownerId,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            };
            database.LabelGrants.Add(grant);
            return grant.Id;
        }

        public Task SaveChangesAsync() => database.SaveChangesAsync();
    }
}
