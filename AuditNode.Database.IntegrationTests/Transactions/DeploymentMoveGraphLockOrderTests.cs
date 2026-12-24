using System.Data.Common;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using AppEntity = AuditNode.Domain.Entities.Application;

namespace AuditNode.Database.IntegrationTests.Transactions;

/// <summary>
/// The move graph adjuster reads and writes the owner's saved graph inside the move transaction. A
/// graph save that commits between its read and its lock would be overwritten with old positions, so
/// the owner state row is locked before the topology nodes are read, as <c>TopologyCommandService</c>
/// does.
/// </summary>
[Trait("Category", "PostgreSQL")]
[Trait("Suite", "Relational")]
[Collection(PostgreSqlCollection.Name)]
public sealed class DeploymentMoveGraphLockOrderTests(PostgreSqlDatabaseFixture database)
{
    [Fact]
    public async Task The_owner_state_row_is_locked_before_the_topology_nodes_are_read()
    {
        var fixture = await SeedAsync(database.ConnectionString);
        var recorder = new CommandRecorder();
        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(database.ConnectionString)
            .AddInterceptors(recorder)
            .Options;
        await using var context = new AuditDbContext(options);

        var changed = await new DeploymentMoveGraphAdjuster().ApplyAsync(
            context, fixture.Owner, [fixture.MappingId], fixture.TargetServerId);
        await context.SaveChangesAsync();

        changed.Should().BeTrue("the application node follows the box of the target server");
        var lockIndex = recorder.Commands.FindIndex(command =>
            command.Contains("owner_catalog_states", StringComparison.OrdinalIgnoreCase) &&
            command.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase));
        var nodesReadIndex = recorder.Commands.FindIndex(command =>
            command.Contains("topology_nodes", StringComparison.OrdinalIgnoreCase));
        lockIndex.Should().BeGreaterThanOrEqualTo(0, "the owner state row is locked in the transaction");
        nodesReadIndex.Should().BeGreaterThanOrEqualTo(0, "the saved nodes are read");
        lockIndex.Should().BeLessThan(nodesReadIndex,
            "the owner state row is locked before the topology nodes are read");
    }

    private static async Task<Fixture> SeedAsync(string connectionString)
    {
        var owner = $"move-lock-owner-{Guid.NewGuid():N}";
        var datacenter = new Datacenter
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Name = "Move lock", Location = "Test"
        };
        var sourceServer = Server(owner, datacenter.Id, "move-lock-source", "10.243.1.1");
        var targetServer = Server(owner, datacenter.Id, "move-lock-target", "10.243.1.2");
        var app = new AppEntity
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, AppCode = $"MOVE-LOCK-{Guid.NewGuid():N}"[..24],
            AppName = "Alpha", OwnerTeam = "core", Risk = "LOW", Icon = string.Empty, TechStack = "dotnet"
        };
        var mapping = new PortMapping
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, ServerId = sourceServer.Id, AppId = app.Id,
            PortNumber = 8081, Protocol = "TCP"
        };
        var sourceBox = Node(owner, "server", "move-lock-source", 100, 100, sourceServer.Id);
        var targetBox = Node(owner, "server", "move-lock-target", 800, 100, targetServer.Id);
        var appNode = new TopologyNode
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, NodeType = "application", Label = "Alpha",
            X = 40, Y = 60, ParentNodeId = sourceBox.Id, ReferenceId = mapping.Id
        };
        var state = new OwnerCatalogState { OwnerUserId = owner, TopologyVersion = 2 };

        await using var context = new AuditDbContext(
            new DbContextOptionsBuilder<AuditDbContext>().UseNpgsql(connectionString).Options);
        context.AddRange(datacenter, sourceServer, targetServer, app, mapping, sourceBox, targetBox, appNode, state);
        await context.SaveChangesAsync();
        return new Fixture(owner, sourceServer.Id, targetServer.Id, mapping.Id);
    }

    private static Server Server(string owner, Guid datacenterId, string hostname, string ipAddress) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, DatacenterId = datacenterId, Hostname = hostname,
        IpAddress = ipAddress, OsType = "Linux", Environment = "Production", Status = "Active"
    };

    private static TopologyNode Node(string owner, string nodeType, string label, double x, double y, Guid referenceId) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, NodeType = nodeType, Label = label,
        X = x, Y = y, Width = 300, Height = 200, ReferenceId = referenceId
    };

    private sealed record Fixture(string Owner, Guid SourceServerId, Guid TargetServerId, Guid MappingId);

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
