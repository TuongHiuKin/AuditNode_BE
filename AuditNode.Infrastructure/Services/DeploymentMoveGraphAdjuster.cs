using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AuditNode.Infrastructure.Services;

/// <summary>
/// Keeps a saved topology graph valid when a deployment moves to another server. A saved graph refuses
/// an application node whose parent is the box of another server, so the node follows the box of the
/// target server when the graph has one, at a free place inside it, and otherwise loses its parent
/// while keeping its absolute place. The caller saves; this class only changes tracked entities and
/// raises the owner's topology version when a node changed.
/// </summary>
public sealed class DeploymentMoveGraphAdjuster
{
    // A node WITH a parent stores coordinates relative to the parent; a node WITHOUT a parent stores
    // absolute canvas coordinates. The box geometry mirrors the frontend's dependency graph canvas.
    private const double BoxTitleHeight = 60;
    private const double BoxHeaderHeight = 80;
    private const double BoxMinHeight = 200;
    private const double BoxRowStep = 60;
    private const double PlaceX = 40;

    public async Task<bool> ApplyAsync(
        AuditDbContext context,
        string ownerUserId,
        IReadOnlyCollection<Guid> movedPortMappingIds,
        Guid targetServerId,
        CancellationToken cancellationToken = default)
    {
        if (movedPortMappingIds.Count == 0) return false;

        // Lock the owner state row before reading the nodes, as TopologyCommandService does: a graph
        // save that commits in between would otherwise be overwritten with old positions.
        var state = await LockOwnerStateAsync(context, ownerUserId, cancellationToken);
        var nodes = await context.TopologyNodes.IgnoreQueryFilters()
            .Where(node => node.OwnerUserId == ownerUserId)
            .ToListAsync(cancellationToken);
        var applicationNodes = nodes
            .Where(node => node.NodeType.Equals("application", StringComparison.OrdinalIgnoreCase) &&
                           node.ReferenceId.HasValue &&
                           movedPortMappingIds.Contains(node.ReferenceId.Value))
            .ToList();
        if (applicationNodes.Count == 0) return false;

        var byId = nodes.ToDictionary(node => node.Id);
        var targetBox = nodes.FirstOrDefault(node =>
            node.NodeType.Equals("server", StringComparison.OrdinalIgnoreCase) &&
            node.ReferenceId == targetServerId);
        var changed = false;

        foreach (var node in applicationNodes)
        {
            if (targetBox is not null)
            {
                PlaceInBox(node, targetBox, nodes);
                changed = true;
                continue;
            }

            var (absoluteX, absoluteY) = AbsolutePosition(node, byId);
            var keptPlace = !node.ParentNodeId.HasValue && node.X == absoluteX && node.Y == absoluteY;
            if (keptPlace) continue;
            node.ParentNodeId = null;
            node.X = absoluteX;
            node.Y = absoluteY;
            changed = true;
        }
        if (!changed) return false;

        state.TopologyVersion++;
        state.UpdatedAt = DateTime.UtcNow;
        return true;
    }

    /// <summary>Puts the node below the last child of the box and grows the box when it no longer fits.</summary>
    private static void PlaceInBox(TopologyNode node, TopologyNode box, IReadOnlyList<TopologyNode> nodes)
    {
        var children = nodes
            .Where(child => child.ParentNodeId == box.Id && child.Id != node.Id)
            .ToList();
        var nextY = children.Count == 0 ? BoxTitleHeight : children.Max(child => child.Y) + BoxRowStep;
        node.ParentNodeId = box.Id;
        node.X = PlaceX;
        node.Y = nextY;

        // The box must cover the new row as well as its children, so a child far below the others
        // still fits inside it.
        var requiredHeight = Math.Max(
            BoxMinHeight,
            Math.Max(BoxHeaderHeight + (children.Count + 1) * BoxRowStep, nextY + BoxHeaderHeight));
        if (!box.Height.HasValue || box.Height.Value < requiredHeight)
            box.Height = requiredHeight;
    }

    /// <summary>
    /// Sum of the node's own position and that of every parent up the chain. Coordinates of a child are
    /// relative to its parent, so the root of the chain carries the canvas offset.
    /// </summary>
    private static (double X, double Y) AbsolutePosition(TopologyNode node, IReadOnlyDictionary<Guid, TopologyNode> byId)
    {
        var x = node.X;
        var y = node.Y;
        var visited = new HashSet<Guid> { node.Id };
        var cursor = node.ParentNodeId;
        while (cursor.HasValue && visited.Add(cursor.Value) && byId.TryGetValue(cursor.Value, out var parent))
        {
            x += parent.X;
            y += parent.Y;
            cursor = parent.ParentNodeId;
        }
        return (x, y);
    }

    private static async Task<OwnerCatalogState> LockOwnerStateAsync(
        AuditDbContext context,
        string ownerUserId,
        CancellationToken cancellationToken)
    {
        if (context.Database.IsRelational())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO owner_catalog_states (owner_user_id, topology_version, updated_at) VALUES ({ownerUserId}, 0, CURRENT_TIMESTAMP) ON CONFLICT (owner_user_id) DO NOTHING",
                cancellationToken);
            return await context.OwnerCatalogStates.FromSqlInterpolated(
                    $"SELECT * FROM owner_catalog_states WHERE owner_user_id = {ownerUserId} FOR UPDATE")
                .SingleAsync(cancellationToken);
        }

        var existing = await context.OwnerCatalogStates.SingleOrDefaultAsync(
            item => item.OwnerUserId == ownerUserId, cancellationToken);
        if (existing is not null) return existing;
        existing = new OwnerCatalogState { OwnerUserId = ownerUserId };
        context.OwnerCatalogStates.Add(existing);
        return existing;
    }
}
