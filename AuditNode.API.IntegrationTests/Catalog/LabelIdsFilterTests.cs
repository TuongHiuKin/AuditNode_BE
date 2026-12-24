using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using ApplicationEntity = AuditNode.Domain.Entities.Application;

namespace AuditNode.API.IntegrationTests.Catalog;

/// <summary>
/// BE-157: servers, applications, search and the dependency map accept a repeated labelIds
/// query parameter. These tests run the real HTTP pipeline against PostgreSQL, so a predicate
/// the provider cannot translate surfaces here as a 500 instead of passing on an in-memory store.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class LabelIdsFilterTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    [Fact]
    public async Task Server_list_returns_rows_carrying_any_of_the_label_ids()
    {
        var ownerId = NewUser("labelids-server-any");
        Guid env = default, tier = default, region = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "web");
            region = catalog.Label("region", "eu");
            var datacenter = catalog.Datacenter("any-dc");
            catalog.Server("s-a-env", datacenter, "Prod", env);
            catalog.Server("s-b-tier", datacenter, "Prod", tier);
            catalog.Server("s-c-region", datacenter, "Prod", region);
            catalog.Server("s-d-nolabel", datacenter, "Prod");
        });
        using var client = await ClientAsync(seed.OwnerId);

        var unfiltered = await PageAsync(await client.GetAsync("/api/v1/servers?view=mine&limit=100"));
        unfiltered.Texts("hostname").Should().Equal(
            new[] { "s-a-env", "s-b-tier", "s-c-region", "s-d-nolabel" });

        var filtered = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=100&{LabelIdsQuery([env, tier])}"));

        filtered.Texts("hostname").Should().Equal(
            new[] { "s-a-env", "s-b-tier" },
            "a server matches when it carries at least one of the label ids");
    }

    [Fact]
    public async Task Server_list_matches_the_label_identity_when_two_labels_share_a_value()
    {
        var ownerId = NewUser("labelids-server-identity");
        Guid env = default, tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "prod");
            var datacenter = catalog.Datacenter("identity-dc");
            catalog.Server("s-a-env-prod", datacenter, "Prod", env);
            catalog.Server("s-b-tier-prod", datacenter, "Prod", tier);
        });
        using var client = await ClientAsync(seed.OwnerId);

        var unfiltered = await PageAsync(await client.GetAsync("/api/v1/servers?view=mine&limit=100"));
        unfiltered.Texts("hostname").Should().Equal(new[] { "s-a-env-prod", "s-b-tier-prod" });

        var envPage = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=100&{LabelIdsQuery([env])}"));
        var tierPage = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=100&{LabelIdsQuery([tier])}"));

        envPage.Texts("hostname").Should().Equal(
            new[] { "s-a-env-prod" },
            "env: prod and tier: prod share the value 'prod', and a label id names one of them");
        tierPage.Texts("hostname").Should().Equal(new[] { "s-b-tier-prod" });
    }

    [Fact]
    public async Task Server_list_requires_a_row_to_match_both_label_ids_and_the_label_key_filter()
    {
        var ownerId = NewUser("labelids-server-both");
        Guid env = default, team = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            team = catalog.Label("team", "core");
            var datacenter = catalog.Datacenter("both-dc");
            catalog.Server("s-a-both", datacenter, "Prod", env, team);
            catalog.Server("s-b-key-only", datacenter, "Prod", team);
            catalog.Server("s-c-id-only", datacenter, "Prod", env);
        });
        using var client = await ClientAsync(seed.OwnerId);

        var idsOnly = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=100&{LabelIdsQuery([env])}"));
        idsOnly.Texts("hostname").Should().Equal(new[] { "s-a-both", "s-c-id-only" });

        var combined = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=100&{LabelIdsQuery([env])}&labelKey=team&labelValue=core"));

        combined.Texts("hostname").Should().Equal(
            new[] { "s-a-both" },
            "with labelIds and the labelKey filter together a row must match both");
    }

    [Fact]
    public async Task Application_list_filters_by_label_ids()
    {
        var ownerId = NewUser("labelids-app");
        Guid env = default, tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "web");
            catalog.Application("APP-A", "App A", env);
            catalog.Application("APP-B", "App B", tier);
            catalog.Application("APP-C", "App C");
        });
        using var client = await ClientAsync(seed.OwnerId);

        var unfiltered = await PageAsync(await client.GetAsync("/api/v1/applications?view=mine&limit=100"));
        unfiltered.Texts("appCode").Should().Equal(new[] { "APP-A", "APP-B", "APP-C" });

        var filtered = await PageAsync(await client.GetAsync(
            $"/api/v1/applications?view=mine&limit=100&{LabelIdsQuery([env, tier])}"));

        filtered.Texts("appCode").Should().Equal(
            new[] { "APP-A", "APP-B" },
            "an application matches when it carries at least one of the label ids");
    }

    [Fact]
    public async Task Search_filters_servers_and_applications_by_label_ids()
    {
        var ownerId = NewUser("labelids-search");
        Guid env = default, tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "web");
            var datacenter = catalog.Datacenter("search-dc");
            catalog.Server("searchneedle-server-env", datacenter, "Prod", env);
            catalog.Server("searchneedle-server-tier", datacenter, "Prod", tier);
            catalog.Application("SEARCHNEEDLE-APP", "Searchneedle App", env);
        });
        using var client = await ClientAsync(seed.OwnerId);

        var unfiltered = await PageAsync(await client.GetAsync("/api/v1/search?q=searchneedle&view=mine&limit=100"));
        unfiltered.SearchLabels().Should().BeEquivalentTo(new[]
        {
            "APP:Searchneedle App",
            "SERVER:searchneedle-server-env",
            "SERVER:searchneedle-server-tier"
        });

        var filtered = await PageAsync(await client.GetAsync(
            $"/api/v1/search?q=searchneedle&view=mine&limit=100&{LabelIdsQuery([env])}"));

        filtered.SearchLabels().Should().BeEquivalentTo(
            new[]
            {
                "APP:Searchneedle App",
                "SERVER:searchneedle-server-env"
            },
            "both result types are filtered by the same label ids");
    }

    [Fact]
    public async Task Map_selects_the_servers_that_carry_one_of_the_label_ids()
    {
        var ownerId = NewUser("labelids-map");
        Guid env = default, tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "web");
            var datacenter = catalog.Datacenter("map-dc");
            catalog.Server("s-a-env", datacenter, "Prod", env);
            catalog.Server("s-b-tier", datacenter, "Prod", tier);
            catalog.Server("s-c-nolabel", datacenter, "Prod");
        });
        using var client = await ClientAsync(seed.OwnerId);

        var unfiltered = await MapHostnamesAsync(await client.GetAsync("/api/v1/topology/map"));
        unfiltered.Should().BeEquivalentTo(new[] { "s-a-env", "s-b-tier", "s-c-nolabel" });

        var several = await MapHostnamesAsync(await client.GetAsync(
            $"/api/v1/topology/map?{LabelIdsQuery([env, tier])}"));
        several.Should().BeEquivalentTo(new[] { "s-a-env", "s-b-tier" });

        var one = await MapHostnamesAsync(await client.GetAsync(
            $"/api/v1/topology/map?{LabelIdsQuery([tier])}"));
        one.Should().BeEquivalentTo(new[] { "s-b-tier" });
    }

    [Fact]
    public async Task Map_matches_the_label_identity_when_two_labels_share_a_value()
    {
        var ownerId = NewUser("labelids-map-identity");
        Guid env = default, tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "prod");
            var datacenter = catalog.Datacenter("map-identity-dc");
            catalog.Server("s-a-env-prod", datacenter, "Prod", env);
            catalog.Server("s-b-tier-prod", datacenter, "Prod", tier);
        });
        using var client = await ClientAsync(seed.OwnerId);

        var envMap = await MapHostnamesAsync(await client.GetAsync(
            $"/api/v1/topology/map?{LabelIdsQuery([env])}"));
        var tierMap = await MapHostnamesAsync(await client.GetAsync(
            $"/api/v1/topology/map?{LabelIdsQuery([tier])}"));

        envMap.Should().BeEquivalentTo(
            new[] { "s-a-env-prod" },
            "env: prod and tier: prod share the value 'prod', and a label id names one of them");
        tierMap.Should().BeEquivalentTo(new[] { "s-b-tier-prod" });
    }

    [Fact]
    public async Task Map_label_ids_combine_with_environment_and_datacenter()
    {
        var ownerId = NewUser("labelids-map-combined");
        Guid env = default, tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "web");
            var first = catalog.Datacenter("dc-one");
            var second = catalog.Datacenter("dc-two");
            catalog.Server("s-a-target", first, "Prod", env);
            catalog.Server("s-b-other-datacenter", second, "Prod", env);
            catalog.Server("s-c-other-environment", first, "Staging", env);
            catalog.Server("s-d-other-label", first, "Prod", tier);
        });
        using var client = await ClientAsync(seed.OwnerId);
        var datacenterId = seed.DatacenterId("dc-one");

        var map = await MapHostnamesAsync(await client.GetAsync(
            $"/api/v1/topology/map?{LabelIdsQuery([env])}&environment=Prod&datacenterId={datacenterId}"));

        map.Should().BeEquivalentTo(
            new[] { "s-a-target" },
            "labelIds narrows the same server set that environment and datacenter select");
    }

    [Fact]
    public async Task Map_label_ids_and_the_labels_parameter_must_both_match()
    {
        var ownerId = NewUser("labelids-map-labels");
        Guid env = default, tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "staging");
            var datacenter = catalog.Datacenter("map-labels-dc");
            catalog.Server("s-a-prod", datacenter, "Prod", env);
            catalog.Server("s-b-staging", datacenter, "Staging", tier);
        });
        using var client = await ClientAsync(seed.OwnerId);

        var labelsOnly = await MapHostnamesAsync(await client.GetAsync("/api/v1/topology/map?labels=staging"));
        labelsOnly.Should().BeEquivalentTo(
            new[] { "s-b-staging" },
            "control: the labels parameter keeps working unchanged");

        var both = await MapHostnamesAsync(await client.GetAsync(
            $"/api/v1/topology/map?labels=prod&{LabelIdsQuery([env])}"));
        both.Should().BeEquivalentTo(
            new[] { "s-a-prod" },
            "with labelIds and labels together a server must match both");

        var crossed = await MapHostnamesAsync(await client.GetAsync(
            $"/api/v1/topology/map?labels=staging&{LabelIdsQuery([env])}"));
        crossed.Should().BeEmpty("no server matches both filters");
    }

    [Fact]
    public async Task Label_ids_filter_pages_through_more_than_one_page()
    {
        var ownerId = NewUser("labelids-paging");
        Guid env = default, tier = default, region = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "web");
            region = catalog.Label("region", "eu");
            var datacenter = catalog.Datacenter("paging-dc");
            catalog.Server("s-a-off", datacenter, "Prod", region);
            catalog.Server("s-b-on", datacenter, "Prod", env);
            catalog.Server("s-c-on", datacenter, "Prod", tier);
            catalog.Server("s-d-on", datacenter, "Prod", env);
            catalog.Server("s-e-off", datacenter, "Prod");
        });
        using var client = await ClientAsync(seed.OwnerId);

        var unfiltered = await PageAsync(await client.GetAsync("/api/v1/servers?view=mine&limit=2"));
        unfiltered.Texts("hostname").Should().Equal(
            new[] { "s-a-off", "s-b-on" },
            "control: an unfiltered first page starts with a row the filter removes");

        var first = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=2&{LabelIdsQuery([env, tier])}"));
        first.Texts("hostname").Should().Equal(new[] { "s-b-on", "s-c-on" });
        first.NextCursor.Should().NotBeNull("a third matching row remains");

        var second = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=2&{LabelIdsQuery([env, tier])}&cursor={Uri.EscapeDataString(first.NextCursor!)}"));

        second.Texts("hostname").Should().Equal(new[] { "s-d-on" });
        second.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task A_cursor_is_refused_when_the_label_ids_filter_changes()
    {
        var ownerId = NewUser("labelids-cursor-changed");
        Guid env = default, tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "web");
            var datacenter = catalog.Datacenter("cursor-changed-dc");
            catalog.Server("s-a-off", datacenter, "Prod");
            catalog.Server("s-b-on", datacenter, "Prod", env);
            catalog.Server("s-c-on", datacenter, "Prod", tier);
            catalog.Server("s-d-on", datacenter, "Prod", env);
        });
        using var client = await ClientAsync(seed.OwnerId);

        var first = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=1&{LabelIdsQuery([env])}"));
        var cursor = first.NextCursor;
        cursor.Should().NotBeNull("the filter leaves more than one matching row");

        var changed = await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=1&{LabelIdsQuery([env, tier])}&cursor={Uri.EscapeDataString(cursor!)}");
        changed.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "labelIds is part of the cursor's filter fingerprint");

        var dropped = await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=1&cursor={Uri.EscapeDataString(cursor!)}");
        dropped.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "dropping the labelIds filter also changes the fingerprint");
    }

    [Fact]
    public async Task A_cursor_accepts_reordered_and_repeated_label_ids()
    {
        var ownerId = NewUser("labelids-cursor-order");
        Guid env = default, tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "web");
            var datacenter = catalog.Datacenter("cursor-order-dc");
            catalog.Server("s-a-off", datacenter, "Prod");
            catalog.Server("s-b-on", datacenter, "Prod", env);
            catalog.Server("s-c-on", datacenter, "Prod", tier);
            catalog.Server("s-d-on", datacenter, "Prod", env);
        });
        using var client = await ClientAsync(seed.OwnerId);

        var first = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=2&{LabelIdsQuery([env, tier])}"));
        first.Texts("hostname").Should().Equal(new[] { "s-b-on", "s-c-on" });
        first.NextCursor.Should().NotBeNull();

        var second = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=2&{LabelIdsQuery([tier, env, env])}&cursor={Uri.EscapeDataString(first.NextCursor!)}"));

        second.Texts("hostname").Should().Equal(
            new[] { "s-d-on" },
            "the order and the repetition of the ids do not change the filter fingerprint");
    }

    [Fact]
    public async Task Shared_view_label_ids_only_match_labels_shared_with_the_caller()
    {
        var ownerId = NewUser("labelids-shared-owner");
        var readerId = NewUser("labelids-shared-reader");
        Guid env = default, tier = default;
        await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "prod");
            var datacenter = catalog.Datacenter("shared-dc");
            catalog.Server("s-a-env", datacenter, "Prod", env);
            catalog.Server("s-b-both", datacenter, "Prod", env, tier);
            catalog.Grant(env, readerId);
        });
        using var client = await ClientAsync(readerId);

        var unfiltered = await PageAsync(await client.GetAsync("/api/v1/servers?view=shared&limit=100"));
        unfiltered.Texts("hostname").Should().Equal(
            new[] { "s-a-env", "s-b-both" },
            "control: the granted label keeps both servers visible in the shared view");

        var shared = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=shared&limit=100&{LabelIdsQuery([env])}"));
        shared.Texts("hostname").Should().Equal(new[] { "s-a-env", "s-b-both" });

        var notShared = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=shared&limit=100&{LabelIdsQuery([tier])}"));
        notShared.Texts("hostname").Should().BeEmpty(
            "a label the caller was not given cannot be used as a filter");

        var unknown = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=shared&limit=100&{LabelIdsQuery([Guid.NewGuid()])}"));
        unknown.Texts("hostname").Should().BeEmpty(
            "an id that does not exist and one the caller cannot use give the same answer");
    }

    [Fact]
    public async Task Shared_view_application_list_label_ids_only_match_labels_shared_with_the_caller()
    {
        var ownerId = NewUser("labelids-shared-app-owner");
        var readerId = NewUser("labelids-shared-app-reader");
        Guid env = default, tier = default;
        await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            tier = catalog.Label("tier", "prod");
            catalog.Application("APP-A", "App A", env);
            catalog.Application("APP-B", "App B", env, tier);
            catalog.Grant(env, readerId);
        });
        using var client = await ClientAsync(readerId);

        var unfiltered = await PageAsync(await client.GetAsync("/api/v1/applications?view=shared&limit=100"));
        unfiltered.Texts("appCode").Should().Equal(new[] { "APP-A", "APP-B" });

        var shared = await PageAsync(await client.GetAsync(
            $"/api/v1/applications?view=shared&limit=100&{LabelIdsQuery([env])}"));
        shared.Texts("appCode").Should().Equal(new[] { "APP-A", "APP-B" });

        var notShared = await PageAsync(await client.GetAsync(
            $"/api/v1/applications?view=shared&limit=100&{LabelIdsQuery([tier])}"));
        notShared.Texts("appCode").Should().BeEmpty(
            "a label the caller was not given cannot be used as a filter");
    }

    [Fact]
    public async Task An_unknown_label_id_matches_no_rows()
    {
        var ownerId = NewUser("labelids-unknown");
        Guid env = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            env = catalog.Label("env", "prod");
            var datacenter = catalog.Datacenter("unknown-dc");
            catalog.Server("unknownneedle-server", datacenter, "Prod", env);
            catalog.Application("UNKNOWNAPP", "Unknownneedle App", env);
        });
        using var client = await ClientAsync(seed.OwnerId);
        var unknown = Guid.NewGuid();

        var control = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=100&{LabelIdsQuery([env])}"));
        control.Texts("hostname").Should().Equal(
            new[] { "unknownneedle-server" },
            "control: the seeded label matches its row");

        var servers = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=100&{LabelIdsQuery([unknown])}"));
        servers.Texts("hostname").Should().BeEmpty("an id that does not exist matches nothing");

        var applications = await PageAsync(await client.GetAsync(
            $"/api/v1/applications?view=mine&limit=100&{LabelIdsQuery([unknown])}"));
        applications.Texts("appCode").Should().BeEmpty();

        var search = await PageAsync(await client.GetAsync(
            $"/api/v1/search?q=needle&view=mine&limit=100&{LabelIdsQuery([unknown])}"));
        search.Texts("title").Should().BeEmpty();

        var map = await MapHostnamesAsync(await client.GetAsync(
            $"/api/v1/topology/map?{LabelIdsQuery([unknown])}"));
        map.Should().BeEmpty();
    }

    [Fact]
    public async Task Twenty_label_ids_are_accepted()
    {
        var ownerId = NewUser("labelids-twenty");
        Guid tier = default;
        var seed = await SeedAsync(ownerId, catalog =>
        {
            tier = catalog.Label("tier", "web");
            var datacenter = catalog.Datacenter("twenty-dc");
            catalog.Server("s-a-off", datacenter, "Prod");
            catalog.Server("s-b-on", datacenter, "Prod", tier);
        });
        using var client = await ClientAsync(seed.OwnerId);
        var ids = Enumerable.Range(0, 19).Select(_ => Guid.NewGuid()).Append(tier).ToArray();
        ids.Should().HaveCount(20);

        var page = await PageAsync(await client.GetAsync(
            $"/api/v1/servers?view=mine&limit=100&{LabelIdsQuery(ids)}"));

        page.Texts("hostname").Should().Equal(
            new[] { "s-b-on" },
            "twenty ids are accepted and the last one still filters");
    }

    [Theory]
    [InlineData("/api/v1/servers?view=mine")]
    [InlineData("/api/v1/applications?view=mine")]
    [InlineData("/api/v1/search?q=needle&view=mine")]
    [InlineData("/api/v1/topology/map")]
    public async Task More_than_twenty_label_ids_is_rejected(string path)
    {
        using var client = await ClientAsync(NewUser("labelids-over-limit"));
        var ids = string.Join("&", Enumerable.Range(0, 21).Select(_ => $"labelIds={Guid.NewGuid()}"));

        var response = await client.GetAsync(WithQuery(path, ids));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "at most 20 label ids are accepted");
    }

    [Theory]
    [InlineData("/api/v1/servers?view=mine")]
    [InlineData("/api/v1/applications?view=mine")]
    [InlineData("/api/v1/search?q=needle&view=mine")]
    [InlineData("/api/v1/topology/map")]
    public async Task An_empty_label_id_is_rejected(string path)
    {
        using var client = await ClientAsync(NewUser("labelids-empty"));

        var response = await client.GetAsync(WithQuery(path, "labelIds="));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "an empty label id is not a label id");
    }

    [Fact]
    public async Task An_empty_label_id_beside_a_valid_one_is_rejected()
    {
        using var client = await ClientAsync(NewUser("labelids-empty-mixed"));

        var response = await client.GetAsync(
            $"/api/v1/servers?view=mine&labelIds={Guid.NewGuid()}&labelIds=");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "every id in the list must be a real id");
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

    private static string LabelIdsQuery(IEnumerable<Guid> ids) =>
        string.Join("&", ids.Select(id => $"labelIds={id}"));

    private static async Task<Page> PageAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        var items = root.GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToList();
        var nextCursor = root.TryGetProperty("nextCursor", out var cursor) && cursor.ValueKind == JsonValueKind.String
            ? cursor.GetString()
            : null;
        return new Page(items, nextCursor);
    }

    private static async Task<IReadOnlyList<string>> MapHostnamesAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("servers").EnumerateArray()
            .Select(server => server.GetProperty("hostname").GetString()!)
            .ToList();
    }

    private sealed record Page(IReadOnlyList<JsonElement> Items, string? NextCursor)
    {
        public IReadOnlyList<string> Texts(string property) =>
            Items.Select(item => item.GetProperty(property).GetString()!).ToList();

        public IReadOnlyList<string> SearchLabels() =>
            Items.Select(item => $"{item.GetProperty("type").GetString()}:{item.GetProperty("title").GetString()}").ToList();
    }

    private async Task<Seed> SeedAsync(string ownerId, Action<Seed> build)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var seed = new Seed(scope.ServiceProvider.GetRequiredService<AuditDbContext>(), ownerId);
        build(seed);
        await seed.SaveChangesAsync();
        return seed;
    }

    /// <summary>Adds catalog rows for one owner. Ids are remembered by name so a test can name them again.</summary>
    private sealed class Seed(AuditDbContext database, string ownerId)
    {
        private readonly Dictionary<string, Guid> _servers = [];
        private readonly Dictionary<string, Guid> _applications = [];
        private readonly Dictionary<string, Guid> _labels = [];
        private readonly Dictionary<string, Guid> _datacenters = [];
        private int _nextIp;

        public string OwnerId => ownerId;

        public Guid Label(string key, string value)
        {
            var label = new Label
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerId, Key = key, Value = value, Kind = LabelKinds.Business
            };
            database.Labels.Add(label);
            _labels[$"{key}:{value}"] = label.Id;
            return label.Id;
        }

        public Guid Datacenter(string name)
        {
            var datacenter = new Datacenter
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerId, Name = name, Location = "test"
            };
            database.Datacenters.Add(datacenter);
            _datacenters[name] = datacenter.Id;
            return datacenter.Id;
        }

        public Guid DatacenterId(string name) => _datacenters[name];

        public Guid Server(string hostname, Guid datacenterId, string environment, params Guid[] labelIds)
        {
            var ordinal = ++_nextIp;
            var server = new Server
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerId, DatacenterId = datacenterId,
                Hostname = hostname, IpAddress = $"10.157.{ordinal / 254}.{(ordinal % 254) + 1}",
                OsType = "Linux", Environment = environment, Status = "Online"
            };
            database.Servers.Add(server);
            foreach (var labelId in labelIds)
                database.ServerLabels.Add(new ServerLabel
                {
                    ServerId = server.Id, LabelId = labelId, OwnerUserId = ownerId
                });
            _servers[hostname] = server.Id;
            return server.Id;
        }

        public Guid Application(string appCode, string appName, params Guid[] labelIds)
        {
            var application = new ApplicationEntity
            {
                Id = Guid.NewGuid(), OwnerUserId = ownerId, AppCode = appCode, AppName = appName,
                OwnerTeam = "test", Risk = "Low", Icon = "app", TechStack = "dotnet"
            };
            database.Applications.Add(application);
            foreach (var labelId in labelIds)
                database.ApplicationLabels.Add(new ApplicationLabel
                {
                    ApplicationId = application.Id, LabelId = labelId, OwnerUserId = ownerId
                });
            _applications[appCode] = application.Id;
            return application.Id;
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
