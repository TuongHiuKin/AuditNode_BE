using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using AppEntity = AuditNode.Domain.Entities.Application;
using static AuditNode.API.IntegrationTests.Applications.MoveApplicationsTestData;

namespace AuditNode.API.IntegrationTests.Applications;

/// <summary>
/// A saved graph refuses an application node whose parent is the box of another server than the one
/// the deployment listens on, so a move has to keep the graph valid by itself: the node follows the
/// target server's box when the graph has one, at a free place inside it, and otherwise loses its
/// parent while keeping its place on the canvas. Either way the topology version moves on when a
/// node changed, so the next save a client makes after reloading the graph succeeds.
///
/// Two coordinate systems live in the saved state, and the tests are built so that mixing them up
/// fails. A node WITH a parent stores x and y relative to the parent's top-left corner: the
/// frontend saves React Flow's node.position unchanged (<c>toTopologyState</c> and
/// <c>restoreTopologyState</c> in the frontend's <c>graphContract.ts</c>). A node WITHOUT a parent
/// stores absolute canvas coordinates. The absolute place of a nested node is the sum of its own
/// position and that of every parent up the chain.
///
/// Inside a server box means, in the box's own coordinates: x &gt;= 0, y &gt;= 60 (the title of the
/// box stays free), x + width &lt;= box width and y + height &lt;= box height, with the box 300 wide,
/// a row every 60 from y 60 and its height <c>serverBoxHeight(count)</c> = max(200, 80 + count * 60).
/// A saved application node usually has no width and height; it counts as 240 x 44
/// (<c>AppNode.tsx</c>). Overlap is compared between children of the same box.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class MoveApplicationsGraphHttpTests(AuditNodeWebApplicationFactory factory)
    : IClassFixture<AuditNodeWebApplicationFactory>
{
    private const string Move = "/api/v1/applications/deployments/move";
    private const string State = "/api/v1/topology/state";
    private const long InitialVersion = 3;

    private const double BoxWidth = 300;
    private const double BoxRowStep = 60;
    private const double BoxTitleHeight = 60;
    private const double BoxHeaderHeight = 80;
    private const double BoxMinHeight = 200;
    private const double AppNodeWidth = 240;
    private const double AppNodeHeight = 44;

    // Source boxes sit away from the origin, so a node saved in absolute coordinates instead of
    // relative ones lands outside its box.
    private const double SourceOneX = 100, SourceOneY = 100;
    private const double SourceTwoX = 450, SourceTwoY = 100;
    private const double TargetX = 800, TargetY = 100;

    // The nested chain: frame (20,10) > group (40,40) > source box (60,60) > node (40,60).
    private const double FrameX = 20, FrameY = 10;
    private const double GroupX = 40, GroupY = 40;
    private const double NestedBoxX = 60, NestedBoxY = 60;

    [Fact]
    public async Task Saving_the_graph_after_a_single_move_keeps_the_node_inside_the_target_box()
    {
        var graph = await SeedGraphAsync(TargetBox.WithFreePlace);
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
        InsideBox(node, state, graph.TargetBoxId!.Value).Should().BeTrue(
            "the node sits at a free place inside the box of the target server");
        Overlaps(node, NodeByReference(state, graph.Catalog.HolderMappingId)).Should().BeFalse("the place is free");
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion + 1);
    }

    [Fact]
    public async Task Saving_the_graph_after_a_multiple_move_keeps_every_node_inside_the_target_box()
    {
        var graph = await SeedGraphAsync(TargetBox.WithFreePlace);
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
        InsideBox(one, state, graph.TargetBoxId!.Value).Should().BeTrue(
            "the node sits at a free place inside the box of the target server");
        InsideBox(two, state, graph.TargetBoxId!.Value).Should().BeTrue(
            "the node sits at a free place inside the box of the target server");
        Overlaps(one, holder).Should().BeFalse("the place is free");
        Overlaps(two, holder).Should().BeFalse("the place is free");
        Overlaps(one, two).Should().BeFalse("each moved node gets its own free place");
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion + 1);
    }

    [Fact]
    public async Task Saving_the_graph_after_a_single_move_without_a_target_box_gives_the_node_its_absolute_place()
    {
        var graph = await SeedGraphAsync(TargetBox.None);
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
        node.GetProperty("x").GetDouble().Should().Be(SourceOneX + 40, "the place stays where the node was on the canvas");
        node.GetProperty("y").GetDouble().Should().Be(SourceOneY + 60);
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion + 1);
    }

    [Fact]
    public async Task Saving_the_graph_after_a_multiple_move_without_a_target_box_gives_every_node_its_absolute_place()
    {
        var graph = await SeedGraphAsync(TargetBox.None);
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
        one.GetProperty("x").GetDouble().Should().Be(SourceOneX + 40);
        one.GetProperty("y").GetDouble().Should().Be(SourceOneY + 60);
        two.GetProperty("x").GetDouble().Should().Be(SourceTwoX + 40);
        two.GetProperty("y").GetDouble().Should().Be(SourceTwoY + 60);
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion + 1);
    }

    [Fact]
    public async Task A_move_out_of_a_nested_box_gives_the_node_the_absolute_place_of_the_whole_chain()
    {
        var graph = await SeedGraphAsync(TargetBox.None, nestSourceBoxes: true);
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
        node.GetProperty("x").GetDouble().Should().Be(FrameX + GroupX + NestedBoxX + 40,
            "the place is the sum of the node and the frame, the group and the box");
        node.GetProperty("y").GetDouble().Should().Be(FrameY + GroupY + NestedBoxY + 60);
    }

    [Fact]
    public async Task A_move_into_a_full_target_box_puts_the_nodes_below_the_last_one_and_grows_the_box()
    {
        var graph = await SeedGraphAsync(TargetBox.Full);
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
        var resident = NodeByReference(state, graph.ResidentMappingId!.Value);
        ParentOf(one).Should().Be(graph.TargetBoxId);
        ParentOf(two).Should().Be(graph.TargetBoxId);
        // Two children sat at y 60 and y 120 of a 200 tall box; the moved pair goes below the last
        // one in steps of 60 and the box grows the way serverBoxHeight grows: 80 + 4 * 60.
        new[] { one.GetProperty("y").GetDouble(), two.GetProperty("y").GetDouble() }
            .Should().BeEquivalentTo(new[] { 180d, 240d });
        BoxHeight(state, graph.TargetBoxId!.Value).Should().Be(BoxHeaderHeight + 4 * BoxRowStep);
        InsideBox(one, state, graph.TargetBoxId!.Value).Should().BeTrue();
        InsideBox(two, state, graph.TargetBoxId!.Value).Should().BeTrue();
        Overlaps(one, holder).Should().BeFalse();
        Overlaps(two, resident).Should().BeFalse();
        Overlaps(one, two).Should().BeFalse();
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion + 1);
    }

    [Fact]
    public async Task A_move_into_a_tall_target_box_never_shrinks_the_box()
    {
        var graph = await SeedGraphAsync(TargetBox.Tall);
        using var client = await ClientAsync(factory, graph.Catalog.Owner);

        var moved = await client.PostAsJsonAsync(
            Move, Body(graph.Catalog.TargetId, Item(graph.Catalog.MappingOneId, 9081)));
        moved.StatusCode.Should().Be(HttpStatusCode.OK);

        var state = await ReadStateAsync(client);
        var saved = await client.PostAsJsonAsync(State, SaveBody(state));
        saved.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "the graph a client reloads after a move must be accepted by the next save");

        var node = NodeByReference(state, graph.Catalog.MappingOneId);
        ParentOf(node).Should().Be(graph.TargetBoxId);
        BoxHeight(state, graph.TargetBoxId!.Value).Should().Be(500, "a box that is tall enough stays as tall as it was");
        InsideBox(node, state, graph.TargetBoxId!.Value).Should().BeTrue();
        Overlaps(node, NodeByReference(state, graph.Catalog.HolderMappingId)).Should().BeFalse();
        Overlaps(node, NodeByReference(state, graph.ResidentMappingId!.Value)).Should().BeFalse();
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion + 1);
    }

    [Fact]
    public async Task A_move_of_an_application_without_a_saved_node_keeps_the_graph_version()
    {
        var graph = await SeedGraphAsync(TargetBox.WithFreePlace, includeOneNode: false);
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

    private static JsonElement NodeById(JsonElement state, Guid nodeId) =>
        state.GetProperty("nodes").EnumerateArray()
            .Single(node => node.GetProperty("id").GetGuid() == nodeId);

    private static Guid? ParentOf(JsonElement node) =>
        node.TryGetProperty("parentNodeId", out var parent) && parent.ValueKind == JsonValueKind.String
            ? parent.GetGuid()
            : null;

    private static double BoxHeight(JsonElement state, Guid boxNodeId) =>
        NodeById(state, boxNodeId).GetProperty("height").GetDouble();

    /// <summary>
    /// Inside the box in the box's own coordinates: the title row stays free, and the node fits
    /// between the box edges. Children of a box are compared with the box, never with the canvas.
    /// </summary>
    private static bool InsideBox(JsonElement node, JsonElement state, Guid boxNodeId)
    {
        var box = NodeById(state, boxNodeId);
        var placed = ChildRectangle(node);
        var width = box.GetProperty("width").GetDouble();
        var height = box.GetProperty("height").GetDouble();
        return placed.X >= 0 && placed.Y >= BoxTitleHeight &&
               placed.X + placed.Width <= width && placed.Y + placed.Height <= height;
    }

    private static bool Overlaps(JsonElement left, JsonElement right)
    {
        var a = ChildRectangle(left);
        var b = ChildRectangle(right);
        return a.X < b.X + b.Width && b.X < a.X + a.Width &&
               a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
    }

    /// <summary>An application node without a saved size draws as 240 x 44.</summary>
    private static (double X, double Y, double Width, double Height) ChildRectangle(JsonElement node) => (
        node.GetProperty("x").GetDouble(),
        node.GetProperty("y").GetDouble(),
        NumberOf(node, "width", AppNodeWidth),
        NumberOf(node, "height", AppNodeHeight));

    private static double NumberOf(JsonElement node, string name, double fallback) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : fallback;

    private async Task<SeededGraph> SeedGraphAsync(
        TargetBox targetBox,
        bool includeOneNode = true,
        bool nestSourceBoxes = false)
    {
        var catalog = await SeedCatalogAsync(factory);
        var owner = catalog.Owner;

        var frame = nestSourceBoxes
            ? Node(owner, "frame", "Zone", FrameX, FrameY, 3000, 2000, null, null)
            : null;
        var group = nestSourceBoxes
            ? Node(owner, "group", "Row", GroupX, GroupY, 2400, 1600, frame!.Id, null)
            : null;
        var sourceOneBox = Node(
            owner, "server", SourceOneHostname,
            nestSourceBoxes ? NestedBoxX : SourceOneX, nestSourceBoxes ? NestedBoxY : SourceOneY,
            BoxWidth, BoxMinHeight, group?.Id, catalog.SourceOneId);
        var sourceTwoBox = Node(
            owner, "server", SourceTwoHostname,
            nestSourceBoxes ? 400 : SourceTwoX, nestSourceBoxes ? NestedBoxY : SourceTwoY,
            BoxWidth, BoxMinHeight, group?.Id, catalog.SourceTwoId);
        var targetBoxNode = targetBox is TargetBox.None
            ? null
            : Node(
                owner, "server", TargetHostname, TargetX, TargetY,
                BoxWidth, targetBox is TargetBox.Tall ? 500 : BoxMinHeight, null, catalog.TargetId);

        var oneNode = AppNode(owner, OneName, 40, 60, sourceOneBox.Id, catalog.MappingOneId);
        var twoNode = AppNode(owner, TwoName, 40, 60, sourceTwoBox.Id, catalog.MappingTwoId);
        var threeNode = AppNode(owner, ThreeName, 40, 120, sourceTwoBox.Id, catalog.MappingThreeId);
        var holderNode = AppNode(
            owner, HolderName, targetBoxNode is null ? TargetX + 20 : 40,
            targetBoxNode is null ? TargetY + 60 : 60,
            targetBoxNode?.Id, catalog.HolderMappingId);

        var residentApp = App(owner, "MOVE-RESIDENT", "Resident");
        var residentMapping = Mapping(owner, catalog.TargetId, residentApp.Id, 8089);
        var residentNode = AppNode(owner, "Resident", 40, 120, targetBoxNode?.Id, residentMapping.Id);

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.AddRange(sourceOneBox, sourceTwoBox, twoNode, threeNode, holderNode);
        if (frame is not null) database.Add(frame);
        if (group is not null) database.Add(group);
        if (targetBoxNode is not null) database.Add(targetBoxNode);
        if (includeOneNode) database.Add(oneNode);
        if (targetBox is TargetBox.Full or TargetBox.Tall)
        {
            database.AddRange(residentApp, residentMapping, residentNode);
        }
        database.OwnerCatalogStates.Add(new OwnerCatalogState
        {
            OwnerUserId = owner, TopologyVersion = InitialVersion
        });
        await database.SaveChangesAsync();

        return new SeededGraph(
            catalog,
            sourceOneBox.Id,
            targetBoxNode?.Id,
            includeOneNode ? oneNode.Id : null,
            twoNode.Id,
            threeNode.Id,
            holderNode.Id,
            targetBox is TargetBox.Full or TargetBox.Tall ? residentMapping.Id : null);
    }

    private static TopologyNode Node(
        string owner, string nodeType, string label,
        double x, double y, double width, double height, Guid? parentNodeId, Guid? referenceId) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, NodeType = nodeType, Label = label,
        X = x, Y = y, Width = width, Height = height, ParentNodeId = parentNodeId, ReferenceId = referenceId
    };

    private static TopologyNode AppNode(
        string owner, string label, double x, double y, Guid? parentNodeId, Guid portMappingId) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, NodeType = "application", Label = label,
        X = x, Y = y, Width = null, Height = null, ParentNodeId = parentNodeId, ReferenceId = portMappingId
    };

    private static AppEntity App(string owner, string code, string name) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, AppCode = code, AppName = name,
        OwnerTeam = "core", Risk = "LOW", Icon = string.Empty, TechStack = "dotnet"
    };

    private static PortMapping Mapping(string owner, Guid serverId, Guid appId, int portNumber) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, ServerId = serverId, AppId = appId,
        PortNumber = portNumber, Protocol = "TCP"
    };

    private enum TargetBox
    {
        None,
        WithFreePlace,
        Full,
        Tall
    }

    private sealed record SeededGraph(
        MoveCatalog Catalog,
        Guid SourceOneBoxId,
        Guid? TargetBoxId,
        Guid? OneNodeId,
        Guid TwoNodeId,
        Guid ThreeNodeId,
        Guid HolderNodeId,
        Guid? ResidentMappingId);
}
