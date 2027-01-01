using System.Net;
using System.Net.Http.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Entities;
using FluentAssertions;
using static AuditNode.API.IntegrationTests.Applications.MoveApplicationsTestData;

namespace AuditNode.API.IntegrationTests.Applications;

/// <summary>
/// Moving several deployments is one request. <c>POST /api/v1/applications/deployments/move/preview</c>
/// reports what would happen, <c>POST /api/v1/applications/deployments/move</c> does it. Both take
/// <c>{ "targetServerId": guid, "items": [{ "portMappingId": guid, "portNumber": int? }] }</c> and
/// answer <c>{ "items": [{ "portMappingId", "applicationId", "applicationName", "currentServerId",
/// "currentServerHostname", "currentPort", "targetPort", "conflict", "conflictApplicationName" }] }</c>.
/// <c>conflict</c> is null, <c>port_in_use</c> (the name of the application that holds the port rides
/// in <c>conflictApplicationName</c>), <c>duplicate_in_request</c> or <c>already_on_target</c>.
/// The move answers 200 with that body, or 409 with the same item list when anything conflicts;
/// either every listed deployment moves or none does.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class MoveApplicationsHttpTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    private const string Preview = "/api/v1/applications/deployments/move/preview";
    private const string Move = "/api/v1/applications/deployments/move";

    // ---------------- Preview: one conflict kind per test ----------------

    [Fact]
    public async Task Preview_of_a_free_target_port_reports_no_conflict_and_changes_nothing()
    {
        var catalog = await SeedCatalogAsync(factory);
        var versionBefore = await ReadVersionAsync(factory, catalog.Owner);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(catalog.MappingOneId)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = ItemOf(await BodyAsync(response), catalog.MappingOneId);
        item.GetProperty("applicationId").GetGuid().Should().Be(catalog.AppOneId);
        item.GetProperty("applicationName").GetString().Should().Be(OneName);
        item.GetProperty("currentServerId").GetGuid().Should().Be(catalog.SourceOneId);
        item.GetProperty("currentServerHostname").GetString().Should().Be(SourceOneHostname);
        item.GetProperty("currentPort").GetInt32().Should().Be(PortOne);
        item.GetProperty("targetPort").GetInt32().Should().Be(PortOne);
        ConflictOf(item).Should().BeNull();

        var stored = await ReadMappingAsync(factory, catalog.MappingOneId);
        stored.ServerId.Should().Be(catalog.SourceOneId);
        stored.PortNumber.Should().Be(PortOne);
        (await ReadVersionAsync(factory, catalog.Owner)).Should().Be(versionBefore);
    }

    [Fact]
    public async Task Preview_names_the_application_that_holds_the_target_port()
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(catalog.MappingOneId, HolderPort)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = ItemOf(await BodyAsync(response), catalog.MappingOneId);
        item.GetProperty("targetPort").GetInt32().Should().Be(HolderPort);
        ConflictOf(item).Should().Be("port_in_use");
        ConflictApplicationNameOf(item).Should().Be(HolderName);
    }

    [Fact]
    public async Task Preview_marks_both_items_when_two_items_ask_for_the_same_target_port()
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(catalog.MappingOneId, 9000), Item(catalog.MappingTwoId, 9000)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await BodyAsync(response);
        var first = ItemOf(body, catalog.MappingOneId);
        var second = ItemOf(body, catalog.MappingTwoId);
        ConflictOf(first).Should().Be("duplicate_in_request");
        ConflictOf(second).Should().Be("duplicate_in_request");
        first.GetProperty("targetPort").GetInt32().Should().Be(9000);
        second.GetProperty("targetPort").GetInt32().Should().Be(9000);
    }

    [Fact]
    public async Task Preview_marks_an_item_that_is_already_on_the_target_server()
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(catalog.HolderMappingId)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = ItemOf(await BodyAsync(response), catalog.HolderMappingId);
        ConflictOf(item).Should().Be("already_on_target");
        item.GetProperty("currentServerId").GetGuid().Should().Be(catalog.TargetId);
        item.GetProperty("currentPort").GetInt32().Should().Be(HolderPort);
        item.GetProperty("targetPort").GetInt32().Should().Be(HolderPort);
    }

    // ---------------- The same body rules on both endpoints ----------------

    [Theory]
    [InlineData(Preview)]
    [InlineData(Move)]
    public async Task A_request_without_items_is_refused(string path)
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(path, Body(catalog.TargetId));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(Preview)]
    [InlineData(Move)]
    public async Task A_request_with_more_than_two_hundred_items_is_refused(string path)
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);
        var items = Enumerable.Range(0, 201)
            .Select(index => Item(Guid.NewGuid(), 7000 + index))
            .ToArray();

        var response = await client.PostAsJsonAsync(path, Body(catalog.TargetId, items));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(Preview)]
    [InlineData(Move)]
    public async Task A_request_that_lists_one_deployment_twice_is_refused(string path)
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            path, Body(catalog.TargetId, Item(catalog.MappingOneId, 9000), Item(catalog.MappingOneId, 9001)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(Preview, 0)]
    [InlineData(Preview, 65536)]
    [InlineData(Move, 0)]
    [InlineData(Move, 65536)]
    public async Task A_request_with_a_port_number_outside_the_port_range_is_refused(string path, int portNumber)
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            path, Body(catalog.TargetId, Item(catalog.MappingOneId, portNumber)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadMappingAsync(factory, catalog.MappingOneId)).PortNumber.Should().Be(PortOne);
    }

    [Theory]
    [InlineData(Preview)]
    [InlineData(Move)]
    public async Task A_request_without_a_target_server_is_refused(string path)
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            path, Body(Guid.Empty, Item(catalog.MappingOneId, 9000)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ---------------- Moving ----------------

    [Fact]
    public async Task Move_moves_three_applications_from_two_servers_and_keeps_every_mapping_id()
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            Move,
            Body(
                catalog.TargetId,
                Item(catalog.MappingOneId, 9081),
                Item(catalog.MappingTwoId, 9082),
                Item(catalog.MappingThreeId, 9083)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await BodyAsync(response);
        ConflictOf(ItemOf(body, catalog.MappingOneId)).Should().BeNull();
        ConflictOf(ItemOf(body, catalog.MappingTwoId)).Should().BeNull();
        ConflictOf(ItemOf(body, catalog.MappingThreeId)).Should().BeNull();

        var one = await ReadMappingAsync(factory, catalog.MappingOneId);
        one.ServerId.Should().Be(catalog.TargetId);
        one.PortNumber.Should().Be(9081);
        one.AppId.Should().Be(catalog.AppOneId);
        var two = await ReadMappingAsync(factory, catalog.MappingTwoId);
        two.ServerId.Should().Be(catalog.TargetId);
        two.PortNumber.Should().Be(9082);
        two.AppId.Should().Be(catalog.AppTwoId);
        var three = await ReadMappingAsync(factory, catalog.MappingThreeId);
        three.ServerId.Should().Be(catalog.TargetId);
        three.PortNumber.Should().Be(9083);
        three.AppId.Should().Be(catalog.AppThreeId);
    }

    [Fact]
    public async Task Move_without_a_port_number_keeps_the_port_the_deployment_listens_on()
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingOneId)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = ItemOf(await BodyAsync(response), catalog.MappingOneId);
        item.GetProperty("targetPort").GetInt32().Should().Be(PortOne);
        var stored = await ReadMappingAsync(factory, catalog.MappingOneId);
        stored.ServerId.Should().Be(catalog.TargetId);
        stored.PortNumber.Should().Be(PortOne);
    }

    [Fact]
    public async Task Move_keeps_the_dependency_that_points_at_the_moved_deployment()
    {
        var catalog = await SeedCatalogAsync(factory);
        var dependencyId = await SeedDependencyAsync(factory, catalog);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingTwoId, 9082)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var dependency = await ReadDependencyAsync(factory, dependencyId);
        dependency.DestPortId.Should().Be(catalog.MappingTwoId);
        dependency.DestAppId.Should().Be(catalog.AppTwoId);

        var map = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/v1/topology/map");
        var connection = map.GetProperty("connections").EnumerateArray()
            .Single(entry => entry.GetProperty("id").GetGuid() == dependencyId);
        connection.GetProperty("destinationPortMappingId").GetGuid().Should().Be(catalog.MappingTwoId);
        connection.GetProperty("destinationServerId").GetGuid().Should().Be(catalog.TargetId);
    }

    [Fact]
    public async Task One_conflicting_port_stops_the_whole_move_and_changes_nothing()
    {
        var catalog = await SeedCatalogAsync(factory);
        var versionBefore = await ReadVersionAsync(factory, catalog.Owner);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingOneId, 9081), Item(catalog.MappingTwoId, HolderPort)));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await BodyAsync(response);
        var conflicting = ItemOf(body, catalog.MappingTwoId);
        ConflictOf(conflicting).Should().Be("port_in_use");
        ConflictApplicationNameOf(conflicting).Should().Be(HolderName);
        conflicting.GetProperty("targetPort").GetInt32().Should().Be(HolderPort);
        ConflictOf(ItemOf(body, catalog.MappingOneId)).Should().BeNull();

        var one = await ReadMappingAsync(factory, catalog.MappingOneId);
        one.ServerId.Should().Be(catalog.SourceOneId);
        one.PortNumber.Should().Be(PortOne);
        var two = await ReadMappingAsync(factory, catalog.MappingTwoId);
        two.ServerId.Should().Be(catalog.SourceTwoId);
        two.PortNumber.Should().Be(PortTwo);
        (await ReadVersionAsync(factory, catalog.Owner)).Should().Be(versionBefore);
    }

    [Fact]
    public async Task A_port_asked_twice_in_one_move_stops_the_whole_move()
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingOneId, 9000), Item(catalog.MappingTwoId, 9000)));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await BodyAsync(response);
        ConflictOf(ItemOf(body, catalog.MappingOneId)).Should().Be("duplicate_in_request");
        ConflictOf(ItemOf(body, catalog.MappingTwoId)).Should().Be("duplicate_in_request");
        (await ReadMappingAsync(factory, catalog.MappingOneId)).ServerId.Should().Be(catalog.SourceOneId);
        (await ReadMappingAsync(factory, catalog.MappingTwoId)).ServerId.Should().Be(catalog.SourceTwoId);
    }

    [Fact]
    public async Task Two_moves_to_the_same_port_at_the_same_time_leave_one_winner_and_one_409()
    {
        var catalog = await SeedCatalogAsync(factory);
        using var firstClient = await ClientAsync(factory, catalog.Owner);
        using var secondClient = await ClientAsync(factory, catalog.Owner);

        var first = firstClient.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingOneId, 9191)));
        var second = secondClient.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingTwoId, 9191)));
        await Task.WhenAll(first, second);

        var responses = new[] { await first, await second };
        responses.Select(response => response.StatusCode)
            .Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);

        var winner = responses.Single(response => response.StatusCode == HttpStatusCode.OK);
        var loser = responses.Single(response => response.StatusCode == HttpStatusCode.Conflict);
        var winnerMappingId = (await BodyAsync(winner)).GetProperty("items").EnumerateArray()
            .Single().GetProperty("portMappingId").GetGuid();
        var winnerAppName = winnerMappingId == catalog.MappingOneId ? OneName : TwoName;
        var loserMappingId = winnerMappingId == catalog.MappingOneId ? catalog.MappingTwoId : catalog.MappingOneId;
        var loserItem = ItemOf(await BodyAsync(loser), loserMappingId);
        ConflictOf(loserItem).Should().Be("port_in_use");
        ConflictApplicationNameOf(loserItem).Should().Be(winnerAppName);

        var onPort = await ReadMappingsOnPortAsync(factory, catalog.Owner, catalog.TargetId, 9191);
        onPort.Should().ContainSingle().Which.Id.Should().Be(winnerMappingId);
    }

    // ---------------- Rights ----------------

    [Fact]
    public async Task A_caller_who_cannot_see_a_deployment_gets_the_same_404_as_for_an_unknown_one()
    {
        var catalog = await SeedCatalogAsync(factory);
        var stranger = NewUser("move-stranger");
        using var client = await ClientAsync(factory, stranger);

        var hidden = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingOneId, 9081)));
        var unknown = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(Guid.NewGuid(), 9081)));
        var hiddenPreview = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(catalog.MappingOneId)));

        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        hiddenPreview.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadMappingAsync(factory, catalog.MappingOneId)).ServerId.Should().Be(catalog.SourceOneId);
    }

    [Fact]
    public async Task A_viewer_grant_cannot_move()
    {
        var catalog = await SeedCatalogAsync(factory);
        var viewer = NewUser("move-viewer");
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, viewer, LabelGrantPermissions.Viewer,
            [catalog.AppOneId], [catalog.SourceOneId, catalog.TargetId]);
        using var client = await ClientAsync(factory, viewer);

        var response = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingOneId, 9081)));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ReadMappingAsync(factory, catalog.MappingOneId)).ServerId.Should().Be(catalog.SourceOneId);
    }

    [Fact]
    public async Task An_editor_needs_edit_rights_on_the_target_server_too()
    {
        var catalog = await SeedCatalogAsync(factory);
        var editor = NewUser("move-editor-target");
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Editor,
            [catalog.AppOneId], [catalog.SourceOneId]);
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Viewer,
            [], [catalog.TargetId]);
        using var client = await ClientAsync(factory, editor);

        var response = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingOneId, 9081)));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ReadMappingAsync(factory, catalog.MappingOneId)).ServerId.Should().Be(catalog.SourceOneId);
    }

    [Fact]
    public async Task An_editor_needs_edit_rights_on_the_source_server_too()
    {
        var catalog = await SeedCatalogAsync(factory);
        var editor = NewUser("move-editor-source");
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Editor,
            [catalog.AppOneId], [catalog.TargetId]);
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Viewer,
            [], [catalog.SourceOneId]);
        using var client = await ClientAsync(factory, editor);

        var response = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingOneId, 9081)));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ReadMappingAsync(factory, catalog.MappingOneId)).ServerId.Should().Be(catalog.SourceOneId);
    }

    [Fact]
    public async Task A_target_server_of_another_owner_is_forbidden()
    {
        var catalog = await SeedCatalogAsync(factory);
        var editor = NewUser("move-editor-owner");
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Editor,
            [catalog.AppOneId], [catalog.SourceOneId]);
        var ownServerOfEditor = await SeedServerAsync(factory, editor, "editor-own-server");
        using var client = await ClientAsync(factory, editor);

        var response = await client.PostAsJsonAsync(
            Move, Body(ownServerOfEditor, Item(catalog.MappingOneId, 9081)));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ReadMappingAsync(factory, catalog.MappingOneId)).ServerId.Should().Be(catalog.SourceOneId);
    }

    // ---------------- Preview rights ----------------

    [Fact]
    public async Task Preview_by_an_editor_without_edit_rights_on_the_target_server_is_forbidden()
    {
        var catalog = await SeedCatalogAsync(factory);
        var editor = NewUser("preview-editor-target");
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Editor,
            [catalog.AppOneId], [catalog.SourceOneId]);
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Viewer,
            [], [catalog.TargetId]);
        var versionBefore = await ReadVersionAsync(factory, catalog.Owner);
        using var client = await ClientAsync(factory, editor);

        var response = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(catalog.MappingOneId, 9081)));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertBodyNamesNoServerAsync(response, catalog);
        var stored = await ReadMappingAsync(factory, catalog.MappingOneId);
        stored.ServerId.Should().Be(catalog.SourceOneId);
        stored.PortNumber.Should().Be(PortOne);
        (await ReadVersionAsync(factory, catalog.Owner)).Should().Be(versionBefore);
    }

    [Fact]
    public async Task Preview_by_an_editor_without_edit_rights_on_the_source_server_is_forbidden()
    {
        var catalog = await SeedCatalogAsync(factory);
        var editor = NewUser("preview-editor-source");
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Editor,
            [catalog.AppOneId], [catalog.TargetId]);
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Viewer,
            [], [catalog.SourceOneId]);
        var versionBefore = await ReadVersionAsync(factory, catalog.Owner);
        using var client = await ClientAsync(factory, editor);

        var response = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(catalog.MappingOneId, 9081)));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertBodyNamesNoServerAsync(response, catalog);
        var stored = await ReadMappingAsync(factory, catalog.MappingOneId);
        stored.ServerId.Should().Be(catalog.SourceOneId);
        stored.PortNumber.Should().Be(PortOne);
        (await ReadVersionAsync(factory, catalog.Owner)).Should().Be(versionBefore);
    }

    [Fact]
    public async Task Preview_by_a_viewer_grant_is_forbidden()
    {
        var catalog = await SeedCatalogAsync(factory);
        var viewer = NewUser("preview-viewer");
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, viewer, LabelGrantPermissions.Viewer,
            [catalog.AppOneId], [catalog.SourceOneId, catalog.TargetId]);
        var versionBefore = await ReadVersionAsync(factory, catalog.Owner);
        using var client = await ClientAsync(factory, viewer);

        var response = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(catalog.MappingOneId)));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertBodyNamesNoServerAsync(response, catalog);
        var stored = await ReadMappingAsync(factory, catalog.MappingOneId);
        stored.ServerId.Should().Be(catalog.SourceOneId);
        stored.PortNumber.Should().Be(PortOne);
        (await ReadVersionAsync(factory, catalog.Owner)).Should().Be(versionBefore);
    }

    /// <summary>A refused preview carries no server name or identifier in its body.</summary>
    private static async Task AssertBodyNamesNoServerAsync(HttpResponseMessage response, MoveCatalog catalog)
    {
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(SourceOneHostname);
        body.Should().NotContain(SourceTwoHostname);
        body.Should().NotContain(TargetHostname);
        body.Should().NotContain(catalog.SourceOneId.ToString());
        body.Should().NotContain(catalog.SourceTwoId.ToString());
        body.Should().NotContain(catalog.TargetId.ToString());
    }
}
