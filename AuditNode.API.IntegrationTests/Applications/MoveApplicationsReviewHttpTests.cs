using System.Net;
using System.Net.Http.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Entities;
using FluentAssertions;
using static AuditNode.API.IntegrationTests.Applications.MoveApplicationsTestData;

namespace AuditNode.API.IntegrationTests.Applications;

/// <summary>
/// Extra cases requested by the RED review: an item already on the target is a conflict for the move,
/// the answer for a deployment the caller cannot see has the same body as for an unknown one, and a
/// conflict names the holding application only when the caller can read it.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class MoveApplicationsReviewHttpTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    private const string Preview = "/api/v1/applications/deployments/move/preview";
    private const string Move = "/api/v1/applications/deployments/move";

    [Fact]
    public async Task Moving_a_deployment_that_is_already_on_the_target_server_is_a_conflict_and_changes_nothing()
    {
        var catalog = await SeedCatalogAsync(factory);
        using var client = await ClientAsync(factory, catalog.Owner);

        var response = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.HolderMappingId, 9080)));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var item = ItemOf(await BodyAsync(response), catalog.HolderMappingId);
        ConflictOf(item).Should().Be("already_on_target");
        var stored = await ReadMappingAsync(factory, catalog.HolderMappingId);
        stored.ServerId.Should().Be(catalog.TargetId);
        stored.PortNumber.Should().Be(HolderPort);
    }

    [Fact]
    public async Task The_404_answer_for_a_deployment_the_caller_cannot_see_has_the_same_body_as_for_an_unknown_one()
    {
        var catalog = await SeedCatalogAsync(factory);
        var stranger = NewUser("move-stranger-body");
        using var client = await ClientAsync(factory, stranger);

        var hiddenMove = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingOneId, 9081)));
        var unknownMove = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(Guid.NewGuid(), 9081)));
        var hiddenPreview = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(catalog.MappingOneId)));
        var unknownPreview = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(Guid.NewGuid())));

        hiddenMove.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknownMove.StatusCode.Should().Be(HttpStatusCode.NotFound);
        hiddenPreview.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknownPreview.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await hiddenMove.Content.ReadAsStringAsync()).Should().Be(await unknownMove.Content.ReadAsStringAsync());
        (await hiddenPreview.Content.ReadAsStringAsync()).Should().Be(await unknownPreview.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_holder_the_caller_cannot_read_is_conflict_port_in_use_without_a_name()
    {
        var catalog = await SeedCatalogAsync(factory);
        var editor = NewUser("move-editor-holder");
        await GrantBusinessLabelAsync(
            factory, catalog.Owner, editor, LabelGrantPermissions.Editor,
            [catalog.AppOneId], [catalog.SourceOneId, catalog.TargetId]);
        using var client = await ClientAsync(factory, editor);

        var preview = await client.PostAsJsonAsync(
            Preview, Body(catalog.TargetId, Item(catalog.MappingOneId, HolderPort)));
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        var previewItem = ItemOf(await BodyAsync(preview), catalog.MappingOneId);
        ConflictOf(previewItem).Should().Be("port_in_use");
        ConflictApplicationNameOf(previewItem).Should().BeNull("the editor cannot read the holder application");

        var moved = await client.PostAsJsonAsync(
            Move, Body(catalog.TargetId, Item(catalog.MappingOneId, HolderPort)));
        moved.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var movedItem = ItemOf(await BodyAsync(moved), catalog.MappingOneId);
        ConflictOf(movedItem).Should().Be("port_in_use");
        ConflictApplicationNameOf(movedItem).Should().BeNull("the editor cannot read the holder application");
        (await ReadMappingAsync(factory, catalog.MappingOneId)).ServerId.Should().Be(catalog.SourceOneId);
    }
}
