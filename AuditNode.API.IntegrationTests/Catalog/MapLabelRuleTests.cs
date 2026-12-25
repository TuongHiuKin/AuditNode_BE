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
/// BE-159: the dependency map and the topology tree follow the label rule of the inventory lists.
/// A caller with a grant reads only the labels shared with them, both in the labels a node returns
/// and in the labels filter (key, value and key:value); the owner of the catalog keeps every
/// label. These tests run the real HTTP pipeline against PostgreSQL.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class MapLabelRuleTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    [Fact]
    public async Task The_map_labels_follow_the_inventory_label_rule_for_a_caller_with_a_grant_and_for_the_owner()
    {
        var ownerId = NewUser("map-label-map-owner");
        var readerId = NewUser("map-label-map-reader");
        await SeedAsync(ownerId, catalog =>
        {
            var env = catalog.Label("env", "prod");
            var tier = catalog.Label("tier", "gold");
            var datacenter = catalog.Datacenter("map-label-dc");
            catalog.Server("label-both", datacenter, "Prod", env, tier);
            catalog.Grant(env, readerId);
        });
        using var reader = await ClientAsync(readerId);
        using var owner = await ClientAsync(ownerId);

        var readerMap = LabelsByHostname(await MapAsync(
            await reader.GetAsync($"/api/v1/topology/map?ownerUserId={ownerId}")));
        readerMap.Should().ContainKey("label-both", "control: the shared label keeps the server on the map");
        readerMap["label-both"].Should().BeEquivalentTo(
            new[] { "env:prod" },
            "a caller with a grant reads only the labels shared with them");

        var ownerMap = LabelsByHostname(await MapAsync(await owner.GetAsync("/api/v1/topology/map")));
        ownerMap["label-both"].Should().BeEquivalentTo(
            new[] { "env:prod", "tier:gold" },
            "the owner of the catalog keeps every label");
    }

    [Fact]
    public async Task The_tree_labels_follow_the_inventory_label_rule_for_a_caller_with_a_grant_and_for_the_owner()
    {
        var ownerId = NewUser("map-label-tree-owner");
        var readerId = NewUser("map-label-tree-reader");
        await SeedAsync(ownerId, catalog =>
        {
            var env = catalog.Label("env", "prod");
            var tier = catalog.Label("tier", "gold");
            var datacenter = catalog.Datacenter("map-label-tree-dc");
            catalog.Server("tree-both", datacenter, "Prod", env, tier);
            catalog.Grant(env, readerId);
        });
        using var reader = await ClientAsync(readerId);
        using var owner = await ClientAsync(ownerId);

        var readerTree = TreeLabelsByHostname(await TreeAsync(
            await reader.GetAsync($"/api/v1/topology/tree?ownerUserId={ownerId}")));
        readerTree.Should().ContainKey("tree-both", "control: the shared label keeps the server in the tree");
        readerTree["tree-both"].Should().BeEquivalentTo(
            new[] { "env:prod" },
            "the tree follows the same label rule as the map");

        var ownerTree = TreeLabelsByHostname(await TreeAsync(
            await owner.GetAsync("/api/v1/topology/tree")));
        ownerTree["tree-both"].Should().BeEquivalentTo(
            new[] { "env:prod", "tier:gold" },
            "the owner of the catalog keeps every label");
    }

    [Theory]
    [InlineData("tier")]
    [InlineData("gold")]
    [InlineData("tier:gold")]
    public async Task The_map_labels_filter_follows_the_inventory_label_rule_for_a_caller_with_a_grant(string filter)
    {
        var ownerId = NewUser("map-label-map-filter-owner");
        var readerId = NewUser("map-label-map-filter-reader");
        await SeedAsync(ownerId, catalog =>
        {
            var env = catalog.Label("env", "prod");
            var tier = catalog.Label("tier", "gold");
            var datacenter = catalog.Datacenter("map-label-map-filter-dc");
            catalog.Server("filter-gold-only", datacenter, "Prod", tier);
            catalog.Server("filter-both", datacenter, "Prod", env, tier);
            catalog.Server("filter-env-only", datacenter, "Prod", env);
            catalog.Grant(env, readerId);
        });
        using var reader = await ClientAsync(readerId);
        using var owner = await ClientAsync(ownerId);
        var scope = $"ownerUserId={ownerId}";
        var encoded = Uri.EscapeDataString(filter);

        var readerControl = await MapHostnamesAsync(
            await reader.GetAsync($"/api/v1/topology/map?{scope}&labels=env%3Aprod"));
        readerControl.Should().BeEquivalentTo(
            new[] { "filter-both", "filter-env-only" },
            "control: a shared label still filters the map");

        var readerMap = await MapHostnamesAsync(
            await reader.GetAsync($"/api/v1/topology/map?{scope}&labels={encoded}"));
        readerMap.Should().BeEmpty(
            "a label the caller was not given filters the map the way an unknown label does");

        var ownerMap = await MapHostnamesAsync(
            await owner.GetAsync($"/api/v1/topology/map?labels={encoded}"));
        ownerMap.Should().BeEquivalentTo(
            new[] { "filter-gold-only", "filter-both" },
            "the owner's labels filter keeps matching every label of the catalog");
    }

    [Theory]
    [InlineData("tier")]
    [InlineData("gold")]
    [InlineData("tier:gold")]
    public async Task The_tree_labels_filter_follows_the_inventory_label_rule_for_a_caller_with_a_grant(string filter)
    {
        var ownerId = NewUser("map-label-tree-filter-owner");
        var readerId = NewUser("map-label-tree-filter-reader");
        await SeedAsync(ownerId, catalog =>
        {
            var env = catalog.Label("env", "prod");
            var tier = catalog.Label("tier", "gold");
            var datacenter = catalog.Datacenter("map-label-tree-filter-dc");
            catalog.Server("tree-filter-gold-only", datacenter, "Prod", tier);
            catalog.Server("tree-filter-both", datacenter, "Prod", env, tier);
            catalog.Server("tree-filter-env-only", datacenter, "Prod", env);
            catalog.Grant(env, readerId);
        });
        using var reader = await ClientAsync(readerId);
        using var owner = await ClientAsync(ownerId);
        var scope = $"ownerUserId={ownerId}";
        var encoded = Uri.EscapeDataString(filter);

        var readerControl = TreeHostnames(await TreeAsync(
            await reader.GetAsync($"/api/v1/topology/tree?{scope}&labels=env%3Aprod")));
        readerControl.Should().BeEquivalentTo(
            new[] { "tree-filter-both", "tree-filter-env-only" },
            "control: a shared label still filters the tree");

        var readerTree = await TreeAsync(
            await reader.GetAsync($"/api/v1/topology/tree?{scope}&labels={encoded}"));
        readerTree.SelectMany(datacenter => datacenter.Servers).Select(server => server.Hostname)
            .Should().BeEmpty("the tree filters by the same shared labels as the map");
        readerTree.Should().BeEmpty(
            "a datacenter must not appear because of a server whose label the caller does not have");

        var ownerTree = TreeHostnames(await TreeAsync(
            await owner.GetAsync($"/api/v1/topology/tree?labels={encoded}")));
        ownerTree.Should().BeEquivalentTo(
            new[] { "tree-filter-gold-only", "tree-filter-both" },
            "the owner's tree filter keeps matching every label of the catalog");
    }

    [Fact]
    public async Task The_map_labels_follow_the_inventory_label_rule_when_a_grant_is_no_longer_live()
    {
        var ownerId = NewUser("map-label-map-grants-owner");
        var bothReader = NewUser("map-label-map-grants-both");
        var revokedReader = NewUser("map-label-map-grants-revoked");
        var expiredReader = NewUser("map-label-map-grants-expired");
        var onlyRevokedReader = NewUser("map-label-map-grants-only-revoked");
        await SeedAsync(ownerId, catalog =>
        {
            var env = catalog.Label("env", "prod");
            var tier = catalog.Label("tier", "gold");
            var datacenter = catalog.Datacenter("map-label-map-grants-dc");
            catalog.Server("grant-both", datacenter, "Prod", env, tier);

            catalog.Grant(env, bothReader);
            catalog.Grant(tier, bothReader);

            catalog.Grant(env, revokedReader);
            catalog.Grant(tier, revokedReader, revokedAt: DateTime.UtcNow.AddMinutes(-5));

            catalog.Grant(env, expiredReader);
            catalog.Grant(tier, expiredReader, expiresAt: DateTime.UtcNow.AddMinutes(-30));

            catalog.Grant(env, onlyRevokedReader, revokedAt: DateTime.UtcNow.AddMinutes(-5));
        });
        var scope = $"ownerUserId={ownerId}";

        using (var client = await ClientAsync(bothReader))
        {
            var map = LabelsByHostname(await MapAsync(
                await client.GetAsync($"/api/v1/topology/map?{scope}")));
            map["grant-both"].Should().BeEquivalentTo(
                new[] { "env:prod", "tier:gold" },
                "two live grants from the same owner return both labels");
        }

        using (var client = await ClientAsync(revokedReader))
        {
            var map = LabelsByHostname(await MapAsync(
                await client.GetAsync($"/api/v1/topology/map?{scope}")));
            map.Should().ContainKey("grant-both", "control: the live grant keeps the server on the map");
            map["grant-both"].Should().BeEquivalentTo(
                new[] { "env:prod" },
                "a revoked grant takes its label away");
        }

        using (var client = await ClientAsync(expiredReader))
        {
            var map = LabelsByHostname(await MapAsync(
                await client.GetAsync($"/api/v1/topology/map?{scope}")));
            map.Should().ContainKey("grant-both", "control: the live grant keeps the server on the map");
            map["grant-both"].Should().BeEquivalentTo(
                new[] { "env:prod" },
                "an expired grant takes its label away");
        }

        using (var client = await ClientAsync(onlyRevokedReader))
        {
            var map = await MapHostnamesAsync(await client.GetAsync($"/api/v1/topology/map?{scope}"));
            map.Should().BeEmpty("a revoked grant counts as no grant at all");
        }
    }

    [Fact]
    public async Task The_tree_labels_follow_the_inventory_label_rule_when_a_grant_is_no_longer_live()
    {
        var ownerId = NewUser("map-label-tree-grants-owner");
        var bothReader = NewUser("map-label-tree-grants-both");
        var revokedReader = NewUser("map-label-tree-grants-revoked");
        var expiredReader = NewUser("map-label-tree-grants-expired");
        var onlyExpiredReader = NewUser("map-label-tree-grants-only-expired");
        await SeedAsync(ownerId, catalog =>
        {
            var env = catalog.Label("env", "prod");
            var tier = catalog.Label("tier", "gold");
            var datacenter = catalog.Datacenter("map-label-tree-grants-dc");
            catalog.Server("tree-grant-both", datacenter, "Prod", env, tier);

            catalog.Grant(env, bothReader);
            catalog.Grant(tier, bothReader);

            catalog.Grant(env, revokedReader);
            catalog.Grant(tier, revokedReader, revokedAt: DateTime.UtcNow.AddMinutes(-5));

            catalog.Grant(env, expiredReader);
            catalog.Grant(tier, expiredReader, expiresAt: DateTime.UtcNow.AddMinutes(-30));

            catalog.Grant(env, onlyExpiredReader, expiresAt: DateTime.UtcNow.AddMinutes(-30));
        });
        var scope = $"ownerUserId={ownerId}";

        using (var client = await ClientAsync(bothReader))
        {
            var tree = TreeLabelsByHostname(await TreeAsync(
                await client.GetAsync($"/api/v1/topology/tree?{scope}")));
            tree["tree-grant-both"].Should().BeEquivalentTo(
                new[] { "env:prod", "tier:gold" },
                "two live grants from the same owner return both labels");
        }

        using (var client = await ClientAsync(revokedReader))
        {
            var tree = TreeLabelsByHostname(await TreeAsync(
                await client.GetAsync($"/api/v1/topology/tree?{scope}")));
            tree.Should().ContainKey("tree-grant-both", "control: the live grant keeps the server in the tree");
            tree["tree-grant-both"].Should().BeEquivalentTo(
                new[] { "env:prod" },
                "a revoked grant takes its label away");
        }

        using (var client = await ClientAsync(expiredReader))
        {
            var tree = TreeLabelsByHostname(await TreeAsync(
                await client.GetAsync($"/api/v1/topology/tree?{scope}")));
            tree.Should().ContainKey("tree-grant-both", "control: the live grant keeps the server in the tree");
            tree["tree-grant-both"].Should().BeEquivalentTo(
                new[] { "env:prod" },
                "an expired grant takes its label away");
        }

        using (var client = await ClientAsync(onlyExpiredReader))
        {
            var tree = await TreeAsync(await client.GetAsync($"/api/v1/topology/tree?{scope}"));
            tree.Should().BeEmpty("an expired grant counts as no grant at all");
        }
    }

    [Fact]
    public async Task The_map_and_the_server_list_return_the_same_labels_to_a_caller_with_a_grant()
    {
        var ownerId = NewUser("map-label-same-owner");
        var readerId = NewUser("map-label-same-reader");
        await SeedAsync(ownerId, catalog =>
        {
            var env = catalog.Label("env", "prod");
            var tier = catalog.Label("tier", "gold");
            var datacenter = catalog.Datacenter("map-label-same-dc");
            catalog.Server("same-both", datacenter, "Prod", env, tier);
            catalog.Server("same-env", datacenter, "Prod", env);
            catalog.Grant(env, readerId);
        });
        using var reader = await ClientAsync(readerId);

        var map = LabelsByHostname(await MapAsync(
            await reader.GetAsync($"/api/v1/topology/map?ownerUserId={ownerId}")));
        var list = LabelsByHostname(await ServerListAsync(
            await reader.GetAsync($"/api/v1/servers?view=shared&ownerUserId={ownerId}&limit=100")));

        list.Should().ContainKey("same-both");
        list["same-both"].Should().BeEquivalentTo(
            new[] { "env:prod" },
            "control: the shared view of the server list returns only the shared label");
        map.Should().ContainKey("same-both");

        map["same-both"].Should().BeEquivalentTo(list["same-both"], "the map and the list follow one label rule");
        map["same-env"].Should().BeEquivalentTo(
            list["same-env"],
            "the same server carries the same labels on the map and in the list");
    }

    [Fact]
    public async Task Tree_paging_with_a_labels_filter_leaves_no_empty_datacenter_page()
    {
        var ownerId = NewUser("map-label-paging-owner");
        var readerId = NewUser("map-label-paging-reader");
        await SeedAsync(ownerId, catalog =>
        {
            var env = catalog.Label("env", "prod");
            var region = catalog.Label("region", "gold");
            var tier = catalog.Label("tier", "gold");

            var hole = catalog.Datacenter("tree-hole-dc");
            catalog.Server("hole-env", hole, "Prod", env);
            catalog.Server("hole-tier", hole, "Prod", tier);

            var first = catalog.Datacenter("tree-first-dc");
            catalog.Server("first-region", first, "Prod", region);

            var second = catalog.Datacenter("tree-second-dc");
            catalog.Server("second-region", second, "Prod", region);

            catalog.Grant(env, readerId);
            catalog.Grant(region, readerId);
        });
        using var owner = await ClientAsync(ownerId);
        using var reader = await ClientAsync(readerId);
        var scope = $"ownerUserId={ownerId}";

        var ownerTree = TreeHostnames(await TreeAsync(
            await owner.GetAsync("/api/v1/topology/tree?labels=gold&take=100")));
        ownerTree.Should().BeEquivalentTo(
            new[] { "hole-tier", "first-region", "second-region" },
            "control: the owner's filter matches a server in each of the three datacenters");

        var pages = new List<TreeDatacenter>();
        for (var skip = 0; skip < 4; skip++)
        {
            pages.AddRange(await TreeAsync(await reader.GetAsync(
                $"/api/v1/topology/tree?{scope}&labels=gold&skip={skip}&take=1")));
        }

        pages.Should().OnlyContain(
            page => page.Servers.Count > 0,
            "a datacenter whose servers were all removed by the filter must not take a page slot");
        pages.SelectMany(page => page.Servers).Select(server => server.Hostname)
            .Should().BeEquivalentTo(
                new[] { "first-region", "second-region" },
                "skip and take page over the datacenters the filter keeps");

        var beyond = await TreeAsync(await reader.GetAsync(
            $"/api/v1/topology/tree?{scope}&labels=gold&skip=2&take=1"));
        beyond.Should().BeEmpty("two matching datacenters fill two pages of one");
    }

    private static string NewUser(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private async Task<HttpClient> ClientAsync(string userId)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.CreateTokenAsync(userId));
        return client;
    }

    private static async Task<JsonDocument> BodyAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<IReadOnlyList<LabelledNode>> MapAsync(HttpResponseMessage response)
    {
        using var document = await BodyAsync(response);
        return document.RootElement.GetProperty("servers").EnumerateArray()
            .Select(server => new LabelledNode(
                server.GetProperty("hostname").GetString()!, LabelsOf(server)))
            .ToList();
    }

    private static async Task<IReadOnlyList<string>> MapHostnamesAsync(HttpResponseMessage response) =>
        (await MapAsync(response)).Select(server => server.Hostname).ToList();

    private static async Task<IReadOnlyList<TreeDatacenter>> TreeAsync(HttpResponseMessage response)
    {
        using var document = await BodyAsync(response);
        return document.RootElement.EnumerateArray()
            .Select(datacenter => new TreeDatacenter(
                datacenter.GetProperty("name").GetString()!,
                datacenter.GetProperty("servers").EnumerateArray()
                    .Select(server => new LabelledNode(
                        server.GetProperty("hostname").GetString()!, LabelsOf(server)))
                    .ToList()))
            .ToList();
    }

    private static IReadOnlyList<string> TreeHostnames(IEnumerable<TreeDatacenter> datacenters) =>
        datacenters.SelectMany(datacenter => datacenter.Servers).Select(server => server.Hostname).ToList();

    private static async Task<IReadOnlyList<LabelledNode>> ServerListAsync(HttpResponseMessage response)
    {
        using var document = await BodyAsync(response);
        return document.RootElement.GetProperty("items").EnumerateArray()
            .Where(item => item.TryGetProperty("hostname", out _))
            .Select(item => new LabelledNode(
                item.GetProperty("hostname").GetString()!, LabelsOf(item)))
            .ToList();
    }

    private static Dictionary<string, List<string>> LabelsByHostname(IEnumerable<LabelledNode> nodes) =>
        nodes.ToDictionary(node => node.Hostname, node => node.Labels.ToList());

    private static Dictionary<string, List<string>> TreeLabelsByHostname(IEnumerable<TreeDatacenter> datacenters) =>
        LabelsByHostname(datacenters.SelectMany(datacenter => datacenter.Servers));

    private static IReadOnlyList<string> LabelsOf(JsonElement node) =>
        node.GetProperty("labels").EnumerateArray()
            .Select(label => $"{label.GetProperty("key").GetString()}:{label.GetProperty("value").GetString()}")
            .OrderBy(label => label, StringComparer.Ordinal)
            .ToList();

    private sealed record LabelledNode(string Hostname, IReadOnlyList<string> Labels);

    private sealed record TreeDatacenter(string Name, IReadOnlyList<LabelledNode> Servers);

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
                Hostname = hostname, IpAddress = $"10.159.{ordinal / 254}.{(ordinal % 254) + 1}",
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

        public Guid Grant(Guid labelId, string granteeUserId, DateTime? expiresAt = null, DateTime? revokedAt = null)
        {
            var grant = new LabelGrant
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerId, LabelId = labelId, GranteeUserId = granteeUserId,
                Permission = LabelGrantPermissions.Viewer, CreatedByUserId = ownerId,
                ExpiresAt = expiresAt, RevokedAt = revokedAt,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            };
            database.LabelGrants.Add(grant);
            return grant.Id;
        }

        public Task SaveChangesAsync() => database.SaveChangesAsync();
    }
}
