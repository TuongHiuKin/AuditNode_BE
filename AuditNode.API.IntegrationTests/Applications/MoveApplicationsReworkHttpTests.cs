using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuditNode.API.IntegrationTests.Fixtures;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AppEntity = AuditNode.Domain.Entities.Application;
using static AuditNode.API.IntegrationTests.Applications.MoveApplicationsTestData;

namespace AuditNode.API.IntegrationTests.Applications;

/// <summary>
/// Two graph cases requested by the review of the move write path: a deployment whose port changes
/// while the server stays the same leaves its node and the topology version alone, and a target box
/// that is too short for the new row grows so that the row fits inside it.
/// </summary>
[Trait("Category", "ApiIntegration")]
public sealed class MoveApplicationsReworkHttpTests(AuditNodeWebApplicationFactory factory)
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
    private const double SourceOneX = 100, SourceOneY = 100;
    private const double TargetX = 800, TargetY = 100;

    [Fact]
    public async Task Changing_only_the_port_on_the_same_server_leaves_the_saved_node_and_the_version_alone()
    {
        var graph = await SeedAsync(GraphKind.SourceBoxWithTwoChildren);
        using var client = await ClientAsync(factory, graph.Catalog.Owner);

        var moved = await client.PutAsJsonAsync(
            $"/api/v1/applications/{graph.Catalog.AppOneId}",
            SingleMoveBody(graph.Catalog.MappingOneId, graph.Catalog.SourceOneId, 9091));
        moved.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var stored = await ReadMappingAsync(factory, graph.Catalog.MappingOneId);
        stored.ServerId.Should().Be(graph.Catalog.SourceOneId, "the server did not change");
        stored.PortNumber.Should().Be(9091);

        var state = await ReadStateAsync(client);
        var node = NodeByReference(state, graph.Catalog.MappingOneId);
        ParentOf(node).Should().Be(graph.SourceOneBoxId, "the node stays in the box of the server it already listens on");
        node.GetProperty("x").GetDouble().Should().Be(40);
        node.GetProperty("y").GetDouble().Should().Be(60,
            "a port-only change does not move the node to the last row of its own box");
        state.GetProperty("version").GetInt64().Should().Be(InitialVersion, "no node changed");
    }

    [Fact]
    public async Task A_move_into_a_short_target_box_grows_it_so_the_new_row_fits()
    {
        var graph = await SeedAsync(GraphKind.ShortTargetBoxWithFarChild);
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
        node.GetProperty("y").GetDouble().Should().Be(500 + BoxRowStep,
            "the node goes below the child that sits far down");
        var y = node.GetProperty("y").GetDouble();
        var height = NodeById(state, graph.TargetBoxId!.Value).GetProperty("height").GetDouble();
        height.Should().BeGreaterThanOrEqualTo(y + BoxHeaderHeight,
            "the box height covers the new row, not only the number of children");
        (y + AppNodeHeight).Should().BeLessThanOrEqualTo(height, "the node fits inside the box");
        InsideBox(node, state, graph.TargetBoxId!.Value).Should().BeTrue();
    }

    private static object SingleMoveBody(Guid portMappingId, Guid serverId, int portNumber) => new
    {
        appName = OneName, ownerTeam = "core", risk = "LOW", icon = "", techStack = "dotnet",
        labels = Array.Empty<object>(), portMappingId, serverId, portNumber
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

    private static bool InsideBox(JsonElement node, JsonElement state, Guid boxNodeId)
    {
        var box = NodeById(state, boxNodeId);
        var x = node.GetProperty("x").GetDouble();
        var y = node.GetProperty("y").GetDouble();
        var width = NumberOf(node, "width", AppNodeWidth);
        var height = NumberOf(node, "height", AppNodeHeight);
        return x >= 0 && y >= BoxTitleHeight &&
               x + width <= box.GetProperty("width").GetDouble() &&
               y + height <= box.GetProperty("height").GetDouble();
    }

    private static double NumberOf(JsonElement node, string name, double fallback) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : fallback;

    private async Task<SeededGraph> SeedAsync(GraphKind kind)
    {
        var catalog = await SeedCatalogAsync(factory);
        var owner = catalog.Owner;
        var sourceOneBox = Node(owner, "server", SourceOneHostname, SourceOneX, SourceOneY, BoxWidth, BoxMinHeight, null, catalog.SourceOneId);
        var sourceTwoBox = Node(owner, "server", SourceTwoHostname, 450, SourceOneY, BoxWidth, BoxMinHeight, null, catalog.SourceTwoId);
        var targetBox = Node(owner, "server", TargetHostname, TargetX, TargetY, BoxWidth, BoxMinHeight, null, catalog.TargetId);

        var oneNode = AppNode(owner, OneName, 40, 60, sourceOneBox.Id, catalog.MappingOneId);
        var twoNode = AppNode(owner, TwoName, 40, 60, sourceTwoBox.Id, catalog.MappingTwoId);
        var threeNode = AppNode(owner, ThreeName, 40, 120, sourceTwoBox.Id, catalog.MappingThreeId);
        var holderNode = AppNode(owner, HolderName, 40, 60, targetBox.Id, catalog.HolderMappingId);

        var extraApp = App(owner, "MOVE-ROW", "Row");
        var extraMapping = Mapping(owner, kind == GraphKind.SourceBoxWithTwoChildren ? catalog.SourceOneId : catalog.TargetId, extraApp.Id, 8089);
        var extraNode = AppNode(
            owner, "Row",
            40,
            kind == GraphKind.ShortTargetBoxWithFarChild ? 500 : 120,
            kind == GraphKind.SourceBoxWithTwoChildren ? sourceOneBox.Id : targetBox.Id,
            extraMapping.Id);

        await using var scope = factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        database.AddRange(sourceOneBox, sourceTwoBox, targetBox, oneNode, twoNode, threeNode, holderNode);
        database.AddRange(extraApp, extraMapping, extraNode);
        database.OwnerCatalogStates.Add(new OwnerCatalogState
        {
            OwnerUserId = owner, TopologyVersion = InitialVersion
        });
        await database.SaveChangesAsync();

        return new SeededGraph(catalog, sourceOneBox.Id, targetBox.Id);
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
        PortNumber = portNumber, Protocol = "TCP", ProbeEnabled = false, ProbeKind = ProbeKinds.Tcp
    };

    private enum GraphKind
    {
        SourceBoxWithTwoChildren,
        ShortTargetBoxWithFarChild
    }

    private sealed record SeededGraph(MoveCatalog Catalog, Guid SourceOneBoxId, Guid? TargetBoxId);
}
