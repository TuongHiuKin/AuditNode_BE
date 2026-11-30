using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using Xunit;

namespace AuditNode.Tests.Repositories;

public sealed class OwnerCatalogTopologyRepositoryTests
{
    [Fact]
    public async Task Full_save_rejects_foreign_owner_resource_without_persisting_graph()
    {
        await using var context = CreateContext();
        var foreignDatacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner-b", Name = "Foreign", Location = "Restricted"
        };
        var foreignServer = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner-b", DatacenterId = foreignDatacenter.Id,
            Hostname = "foreign-server", IpAddress = "10.0.0.2", OsType = "Linux",
            Environment = "Production", Status = "Active"
        };
        context.AddRange(foreignDatacenter, foreignServer);
        await context.SaveChangesAsync();

        var state = new SaveTopologyStateDto
        {
            Version = 0,
            Nodes =
            [
                new TopologyNodeDto
                {
                    Id = Guid.NewGuid(), NodeType = "server", Label = "foreign",
                    ReferenceId = foreignServer.Id
                }
            ],
            Edges = [],
            Dependencies = []
        };

        var result = await Repository(context, "owner-a").SaveTopologyStateAsync(state);

        result.Should().Be(TopologyStateStatus.InvalidReference);
        (await context.TopologyNodes.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await context.TopologyEdges.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await context.OwnerCatalogStates.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Scoped_read_masks_hidden_edge_endpoint_without_leaking_original_identifiers()
    {
        await using var context = CreateContext();
        var visibleServerId = Guid.NewGuid();
        var hiddenServerId = Guid.NewGuid();
        var visibleNodeId = Guid.NewGuid();
        var hiddenNodeId = Guid.NewGuid();
        var edgeId = Guid.NewGuid();
        context.AddRange(
            new OwnerCatalogState { OwnerUserId = "owner", TopologyVersion = 7 },
            new TopologyNode
            {
                Id = visibleNodeId, OwnerUserId = "owner", NodeType = "server",
                Label = "Visible server", ReferenceId = visibleServerId
            },
            new TopologyNode
            {
                Id = hiddenNodeId, OwnerUserId = "owner", NodeType = "server",
                Label = "Secret server", ReferenceId = hiddenServerId
            },
            new TopologyEdge
            {
                Id = edgeId, OwnerUserId = "owner", SourceNodeId = visibleNodeId,
                TargetNodeId = hiddenNodeId, SourceHandle = "source", TargetHandle = "target",
                EdgeType = "network", Label = "secret connection", ReferenceId = Guid.NewGuid()
            });
        await context.SaveChangesAsync();

        var access = new OwnerGraphAccessDto(
            "owner",
            LabelEffectivePermission.Viewer,
            new HashSet<Guid> { visibleServerId },
            new HashSet<Guid>(),
            new HashSet<Guid>(),
            new HashSet<Guid>());
        var repository = Repository(context, "viewer", access);

        var result = await repository.GetTopologyStateAsync("owner");

        result.Version.Should().Be(7);
        result.Nodes.Should().ContainSingle(node => node.Id == visibleNodeId && !node.IsRestricted);
        var restricted = result.Nodes.Should().ContainSingle(node => node.IsRestricted).Subject;
        restricted.NodeType.Should().Be("restricted");
        restricted.Label.Should().Be("External Resource (Restricted)");
        restricted.Id.Should().NotBe(hiddenNodeId);
        restricted.ReferenceId.Should().BeNull();

        var edge = result.Edges.Should().ContainSingle().Subject;
        edge.Id.Should().NotBe(edgeId);
        edge.SourceNodeId.Should().Be(visibleNodeId);
        edge.TargetNodeId.Should().Be(restricted.Id);
        edge.EdgeType.Should().Be("restricted");
        edge.Label.Should().BeEmpty();
        edge.ReferenceId.Should().BeNull();
        result.Nodes.Should().NotContain(node => node.Id == hiddenNodeId || node.ReferenceId == hiddenServerId);
    }

    /// <summary>
    /// A third-party dependency used to be dropped from the map entirely: the query only
    /// selected rows with an app destination, so a saved external dependency produced no
    /// connection and no node. Reloading the canvas therefore lost it.
    /// </summary>
    [Fact]
    public async Task DependencyMap_projects_external_destination_as_connection_and_node()
    {
        await using var context = CreateContext();
        var datacenter = new Datacenter { Id = Guid.NewGuid(), OwnerUserId = "owner", Name = "dc", Location = "lab" };
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", DatacenterId = datacenter.Id,
            Hostname = "app-server", IpAddress = "10.0.0.10", OsType = "Linux",
            Environment = "Production", Status = "Active"
        };
        var application = new AuditNode.Domain.Entities.Application
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", AppCode = "CALLER", AppName = "Caller",
            OwnerTeam = "core", Risk = "LOW", TechStack = "dotnet"
        };
        var mapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", ServerId = server.Id,
            AppId = application.Id, PortNumber = 8080, Protocol = "HTTP"
        };
        var external = new ExternalService
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", Name = "Stripe", Kind = "payment",
            Provider = "Stripe", Endpoint = "https://api.stripe.com", Protocol = "HTTPS",
            Port = 443, Environment = "Production"
        };
        var dependency = new AppDependency
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", SourceAppId = application.Id,
            DestAppId = null, DestPortId = null, ExternalServiceId = external.Id,
            ConnectionType = "HTTPS"
        };
        context.AddRange(datacenter, server, application, mapping, external, dependency);
        await context.SaveChangesAsync();

        var access = new OwnerGraphAccessDto(
            "owner",
            LabelEffectivePermission.Owner,
            new HashSet<Guid> { server.Id },
            new HashSet<Guid> { application.Id },
            new HashSet<Guid> { server.Id },
            new HashSet<Guid> { application.Id });

        var result = await Repository(context, "owner", access).GetDependencyMapAsync(ownerUserId: "owner");

        result.Connections.Should().ContainSingle(connection =>
            connection.ExternalServiceId == external.Id &&
            connection.TargetAppId == null &&
            connection.DestinationPortMappingId == null &&
            connection.SourceAppId == application.Id);
        result.ExternalServices.Should().ContainSingle(service =>
            service.Id == external.Id &&
            service.Name == "Stripe" &&
            service.Kind == "payment" &&
            service.Port == 443 &&
            service.DependentApplicationCount == 1);
    }

    [Fact]
    public async Task DependencyMap_omits_external_services_no_readable_dependency_points_at()
    {
        await using var context = CreateContext();
        var external = new ExternalService
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", Name = "Unused", Kind = "api",
            Protocol = "HTTPS", Environment = "Production"
        };
        context.Add(external);
        await context.SaveChangesAsync();

        var access = new OwnerGraphAccessDto(
            "owner", LabelEffectivePermission.Owner,
            new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>());

        var result = await Repository(context, "owner", access).GetDependencyMapAsync(ownerUserId: "owner");

        result.ExternalServices.Should().BeEmpty();
        result.Connections.Should().BeEmpty();
    }

    /// <summary>
    /// The environment filter used to reach servers only. An operator narrowing the canvas to
    /// Production still saw a Staging third-party service, so the map contradicted the filter
    /// in the toolbar. Datacenter and labels stay unfiltered on purpose: they describe our own
    /// infrastructure, not a system we merely call out to.
    /// </summary>
    [Fact]
    public async Task DependencyMap_filters_external_services_by_environment()
    {
        await using var context = CreateContext();
        var datacenter = new Datacenter { Id = Guid.NewGuid(), OwnerUserId = "owner", Name = "dc", Location = "lab" };
        var server = new Server
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", DatacenterId = datacenter.Id,
            Hostname = "app-server", IpAddress = "10.0.0.10", OsType = "Linux",
            Environment = "Production", Status = "Active"
        };
        var application = new AuditNode.Domain.Entities.Application
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", AppCode = "CALLER", AppName = "Caller",
            OwnerTeam = "core", Risk = "LOW", TechStack = "dotnet"
        };
        var mapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", ServerId = server.Id,
            AppId = application.Id, PortNumber = 8080, Protocol = "HTTP"
        };
        var productionService = new ExternalService
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", Name = "Stripe", Kind = "payment",
            Protocol = "HTTPS", Port = 443, Environment = "Production"
        };
        var stagingService = new ExternalService
        {
            Id = Guid.NewGuid(), OwnerUserId = "owner", Name = "Sandbox", Kind = "payment",
            Protocol = "HTTPS", Port = 443, Environment = "Staging"
        };
        context.AddRange(
            datacenter, server, application, mapping, productionService, stagingService,
            new AppDependency
            {
                Id = Guid.NewGuid(), OwnerUserId = "owner", SourceAppId = application.Id,
                DestAppId = null, DestPortId = null, ExternalServiceId = productionService.Id,
                ConnectionType = "HTTPS"
            },
            new AppDependency
            {
                Id = Guid.NewGuid(), OwnerUserId = "owner", SourceAppId = application.Id,
                DestAppId = null, DestPortId = null, ExternalServiceId = stagingService.Id,
                ConnectionType = "HTTPS"
            });
        await context.SaveChangesAsync();

        var access = new OwnerGraphAccessDto(
            "owner",
            LabelEffectivePermission.Owner,
            new HashSet<Guid> { server.Id },
            new HashSet<Guid> { application.Id },
            new HashSet<Guid> { server.Id },
            new HashSet<Guid> { application.Id });
        var repository = Repository(context, "owner", access);

        var unfiltered = await repository.GetDependencyMapAsync(ownerUserId: "owner");
        unfiltered.ExternalServices.Should().HaveCount(2, "no filter must show every external service reachable from the catalog");

        var production = await repository.GetDependencyMapAsync(environment: "Production", ownerUserId: "owner");
        production.ExternalServices.Should().ContainSingle(service => service.Name == "Stripe");
        production.ExternalServices.Should().NotContain(service => service.Name == "Sandbox");

        var staging = await repository.GetDependencyMapAsync(environment: "Staging", ownerUserId: "owner");
        staging.ExternalServices.Should().ContainSingle(service => service.Name == "Sandbox");
        staging.ExternalServices.Should().NotContain(service => service.Name == "Stripe");
    }

    private static TopologyRepository Repository(
        AuditDbContext context,
        string userId,
        OwnerGraphAccessDto? access = null)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(item => item.UserId).Returns(userId);
        var graphAccess = new Mock<IOwnerGraphAccessService>();
        graphAccess.Setup(service => service.ResolveAsync(
                It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(access ?? new OwnerGraphAccessDto(
                userId,
                LabelEffectivePermission.Owner,
                new HashSet<Guid>(),
                new HashSet<Guid>(),
                new HashSet<Guid>(),
                new HashSet<Guid>()));
        return new TopologyRepository(context, currentUser.Object, graphAccess.Object);
    }

    private static AuditDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AuditDbContext(options);
    }
}
