using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static AuditNode.API.IntegrationTests.Applications.MoveApplicationsTestData;

namespace AuditNode.API.IntegrationTests.Applications;

/// <summary>
/// A saved graph refuses an application node whose parent is the box of another server than the one
/// the deployment listens on, so a move has to keep the graph valid by itself: the node follows the
/// target server's box when the graph has one, at a free place inside it, and otherwise loses its
/// parent while keeping its absolute place. Either way the topology version moves on when a node
/// changed, so the next save a client makes after reloading the graph succeeds.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class MoveApplicationsGraphHttpTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    private const string Move = "/api/v1/applications/deployments/move";
    private const string State = "/api/v1/topology/state";
    private const long InitialVersion = 3;

    [Fact]
    public async Task Saving_the_graph_after_a_single_move_keeps_the_node_inside_the_target_box()
    {
        var graph = await SeedGraphAsync(withTargetBox: true);
        using var client = await ClientAsync(factory, graph.Catalog.Owner);

        var moved = await client.PutAsJsonAsync(
            $"/api/v1/applications/{graph.Catalog.AppOneId}",
            SingleMoveBody(graph.Catalog.MappingOneId, graph.Catalog.TargetId, PortOne));
        moved.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var state = await ReadStateAsync(client);
        var saved = await client.PostAsJsonAsync(State, SaveBody(state));
        saved.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "the graph a client reloads after a move must be accepted by the next save");

        var node = NodeByReference(state, graph.Catalog.MappingOneId);
        ParentOf(node).Should().Be(graph.TargetBoxId);
        InsideBox(node, state, graph.TargetBoxId!.Value).Should().BeTrue("the node sits inside the box of the target server");
        Overlaps(node, NodeByReference(state, graph.Catalog.HolderMappingId)).Should().BeFalse("the place is free");
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion + 1);
    }

    [Fact]
    public async Task Saving_the_graph_after_a_multiple_move_keeps_every_node_inside_the_target_box()
    {
        var graph = await SeedGraphAsync(withTargetBox: true);
        using var client = await ClientAsync(factory, graph.Catalog.Owner);

        var moved = await client.PostAsJsonAsync(
            Move,
            Body(
                graph.Catalog.TargetId,
                Item(graph.Catalog.MappingOneId, 9081),
                Item(graph.Catalog.MappingTwoId, 9082)));
        moved.StatusCode.Should().Be(HttpStatusCode.OK);

        var state = await ReadStateAsync(client);
        var saved = await client.PostAsJsonAsync(State, SaveBody(state));
        saved.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "the graph a client reloads after a move must be accepted by the next save");

        var one = NodeByReference(state, graph.Catalog.MappingOneId);
        var two = NodeByReference(state, graph.Catalog.MappingTwoId);
        var holder = NodeByReference(state, graph.Catalog.HolderMappingId);
        ParentOf(one).Should().Be(graph.TargetBoxId);
        ParentOf(two).Should().Be(graph.TargetBoxId);
        InsideBox(one, state, graph.TargetBoxId!.Value).Should().BeTrue("the node sits inside the box of the target server");
        InsideBox(two, state, graph.TargetBoxId!.Value).Should().BeTrue("the node sits inside the box of the target server");
        Overlaps(one, holder).Should().BeFalse("the place is free");
        Overlaps(two, holder).Should().BeFalse("the place is free");
        Overlaps(one, two).Should().BeFalse("each moved node gets its own free place");
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion + 1);
    }

    [Fact]
    public async Task Saving_the_graph_after_a_single_move_without_a_target_box_drops_the_parent_and_keeps_the_place()
    {
        var graph = await SeedGraphAsync(withTargetBox: false);
        using var client = await ClientAsync(factory, graph.Catalog.Owner);

        var moved = await client.PutAsJsonAsync(
            $"/api/v1/applications/{graph.Catalog.AppOneId}",
            SingleMoveBody(graph.Catalog.MappingOneId, graph.Catalog.TargetId, PortOne));
        moved.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var state = await ReadStateAsync(client);
        var saved = await client.PostAsJsonAsync(State, SaveBody(state));
        saved.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "the graph a client reloads after a move must be accepted by the next save");

        var node = NodeByReference(state, graph.Catalog.MappingOneId);
        ParentOf(node).Should().BeNull("the graph has no box of the target server");
        node.GetProperty("x").GetDouble().Should().Be(20);
        node.GetProperty("y").GetDouble().Should().Be(20);
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion + 1);
    }

    [Fact]
    public async Task Saving_the_graph_after_a_multiple_move_without_a_target_box_drops_every_parent()
    {
        var graph = await SeedGraphAsync(withTargetBox: false);
        using var client = await ClientAsync(factory, graph.Catalog.Owner);

        var moved = await client.PostAsJsonAsync(
            Move,
            Body(
                graph.Catalog.TargetId,
                Item(graph.Catalog.MappingOneId, 9081),
                Item(graph.Catalog.MappingTwoId, 9082)));
        moved.StatusCode.Should().Be(HttpStatusCode.OK);

        var state = await ReadStateAsync(client);
        var saved = await client.PostAsJsonAsync(State, SaveBody(state));
        saved.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "the graph a client reloads after a move must be accepted by the next save");

        var one = NodeByReference(state, graph.Catalog.MappingOneId);
        var two = NodeByReference(state, graph.Catalog.MappingTwoId);
        ParentOf(one).Should().BeNull("the graph has no box of the target server");
        ParentOf(two).Should().BeNull("the graph has no box of the target server");
        one.GetProperty("x").GetDouble().Should().Be(20);
        one.GetProperty("y").GetDouble().Should().Be(20);
        two.GetProperty("x").GetDouble().Should().Be(1020);
        two.GetProperty("y").GetDouble().Should().Be(20);
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion + 1);
    }

    [Fact]
    public async Task A_move_of_an_application_without_a_saved_node_keeps_the_graph_version()
    {
        var graph = await SeedGraphAsync(withTargetBox: true, includeOneNode: false);
        using var client = await ClientAsync(factory, graph.Catalog.Owner);

        var moved = await client.PutAsJsonAsync(
            $"/api/v1/applications/{graph.Catalog.AppOneId}",
            SingleMoveBody(graph.Catalog.MappingOneId, graph.Catalog.TargetId, PortOne));
        moved.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var state = await ReadStateAsync(client);
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion, "no node changed");
        var saved = await client.PostAsJsonAsync(State, SaveBody(state));
        saved.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private static object SingleMoveBody(Guid portMappingId, Guid targetServerId, int portNumber) => new
    {
        appName = OneName, ownerTeam = "core", risk = "LOW", icon = "", techStack = "dotnet",
        labels = Array.Empty<object>(), portMappingId, serverId = targetServerId, portNumber
    };

    private static object SaveBody(JsonElement state) => new
    {
        version = state.GetProperty("version").GetInt64(),
        nodes = state.GetProperty("nodes"),
        edges = state.GetProperty("edges"),
        dependencies = Array.Empty<object>()
    };

    private static async Task<JsonElement> ReadStateAsync(HttpClient client)
    {
        var response = await client.GetAsync(State);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
    }

    private static JsonElement NodeByReference(JsonElement state, Guid referenceId)
    {
        var matches = state.GetProperty("nodes").EnumerateArray()
            .Where(node => node.TryGetProperty("referenceId", out var reference) &&
                           reference.ValueKind == JsonValueKind.String &&
                           reference.GetGuid() == referenceId)
            .ToList();
        matches.Should().ContainSingle($"the graph holds one node for {referenceId}");
        return matches[0];
    }

    private static Guid? ParentOf(JsonElement node) =>
        node.TryGetProperty("parentNodeId", out var parent) && parent.ValueKind == JsonValueKind.String
            ? parent.GetGuid()
            : null;

    private static bool InsideBox(JsonElement node, JsonElement state, Guid boxNodeId)
    {
        var box = state.GetProperty("nodes").EnumerateArray()
            .Single(candidate => candidate.GetProperty("id").GetGuid() == boxNodeId);
        var placed = Rectangle(node);
        var bounds = Rectangle(box);
        return placed.X >= bounds.X && placed.Y >= bounds.Y &&
               placed.X + placed.Width <= bounds.X + bounds.Width &&
               placed.Y + placed.Height <= bounds.Y + bounds.Height;
    }

    private static bool Overlaps(JsonElement left, JsonElement right)
    {
        var a = Rectangle(left);
        var b = Rectangle(right);
        return a.X < b.X + b.Width && b.X < a.X + a.Width &&
               a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
    }

    private static (double X, double Y, double Width, double Height) Rectangle(JsonElement node) => (
        node.GetProperty("x").GetDouble(),
        node.GetProperty("y").GetDouble(),
        NumberOf(node, "width", 200),
        NumberOf(node, "height", 80));

    private static double NumberOf(JsonElement node, string name, double fallback) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : fallback;

    private async Task<SeededGraph> SeedGraphAsync(bool withTargetBox, bool includeOneNode = true)
    {
        var catalog = await SeedCatalogAsync(factory);
        var sourceOneBox = Box(catalog.Owner, "server", SourceOneHostname, 0, 0, catalog.SourceOneId);
        var sourceTwoBox = Box(catalog.Owner, "server", SourceTwoHostname, 1000, 0, catalog.SourceTwoId);
        var targetBox = withTargetBox
            ? Box(catalog.Owner, "server", TargetHostname, 2000, 0, catalog.TargetId)
            : null;
        var oneNode = ApplicationNode(catalog, OneName, 20, 20, catalog.MappingOneId, sourceOneBox.Id);
        var twoNode = ApplicationNode(catalog, TwoName, 1020, 20, catalog.MappingTwoId, sourceTwoBox.Id);
        var threeNode = ApplicationNode(catalog, ThreeName, 1240, 20, catalog.MappingThreeId, sourceTwoBox.Id);
        var holderNode = ApplicationNode(
            catalog, HolderName, targetBox is null ? 20 : 2020, 20, catalog.HolderMappingId, targetBox?.Id);

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.AddRange(sourceOneBox, sourceTwoBox, twoNode, threeNode, holderNode);
        if (targetBox is not null) database.Add(targetBox);
        if (includeOneNode) database.Add(oneNode);
        database.OwnerCatalogStates.Add(new OwnerCatalogState
        {
            OwnerUserId = catalog.Owner, TopologyVersion = InitialVersion
        });
        await database.SaveChangesAsync();

        return new SeededGraph(
            catalog, sourceOneBox.Id, targetBox?.Id, includeOneNode ? oneNode.Id : null, twoNode.Id, threeNode.Id, holderNode.Id);
    }

    private static TopologyNode Box(string owner, string nodeType, string label, double x, double y, Guid referenceId) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, NodeType = nodeType, Label = label,
        X = x, Y = y, Width = 800, Height = 600, ReferenceId = referenceId
    };

    private static TopologyNode ApplicationNode(
        MoveCatalog catalog, string label, double x, double y, Guid portMappingId, Guid? parentNodeId) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = catalog.Owner, NodeType = "application", Label = label,
        X = x, Y = y, Width = 200, Height = 80, ParentNodeId = parentNodeId, ReferenceId = portMappingId
    };

    private sealed record SeededGraph(
        MoveCatalog Catalog,
        Guid SourceOneBoxId,
        Guid? TargetBoxId,
        Guid? OneNodeId,
        Guid TwoNodeId,
        Guid ThreeNodeId,
        Guid HolderNodeId);
}
