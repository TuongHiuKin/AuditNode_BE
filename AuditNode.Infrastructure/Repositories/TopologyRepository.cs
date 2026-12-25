using AuditNode.Domain.Entities;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace AuditNode.Infrastructure.Repositories;

public class TopologyRepository : ITopologyRepository
{
    private readonly AuditDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IOwnerGraphAccessService _graphAccess;

    public TopologyRepository(
        AuditDbContext context,
        ICurrentUserService currentUser,
        IOwnerGraphAccessService graphAccess)
    {
        _context = context;
        _currentUser = currentUser;
        _graphAccess = graphAccess;
    }

    public async Task<TopologyStateDto> GetTopologyStateAsync(string? ownerUserId = null)
    {
        var scope = await ResolveReadScopeAsync(ownerUserId);
        if (scope is null || string.IsNullOrWhiteSpace(_currentUser.UserId)) return new();
        await using var transaction = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead)
            : null;
        var topologyVersion = await _context.OwnerCatalogStates.AsNoTracking()
            .Where(state => state.OwnerUserId == scope.OwnerUserId)
            .Select(state => state.TopologyVersion)
            .SingleOrDefaultAsync();
        var allowedServers = scope.ReadableServerIds;
        var allowedApps = scope.ReadableApplicationIds;
        var allowedMappings = (await _context.PortMappings.IgnoreQueryFilters().Where(x => x.OwnerUserId == scope.OwnerUserId && allowedApps.Contains(x.AppId) && allowedServers.Contains(x.ServerId)).Select(x => x.Id).ToListAsync()).ToHashSet();
        var rawNodes = await _context.TopologyNodes.AsNoTracking()
            .IgnoreQueryFilters()
            .Where(node => node.OwnerUserId == scope.OwnerUserId)
            .OrderBy(node => node.Id)
            .Select(node => new TopologyNodeDto
            {
                Id = node.Id,
                NodeType = node.NodeType,
                Label = node.Label,
                X = node.X,
                Y = node.Y,
                Width = node.Width,
                Height = node.Height,
                ParentNodeId = node.ParentNodeId,
                ReferenceId = node.ReferenceId
            }).ToListAsync();
        var rawById = rawNodes.ToDictionary(x => x.Id);
        var grantedNodeIds = scope.EffectivePermission == LabelEffectivePermission.Owner
            ? rawNodes.Select(node => node.Id).ToHashSet()
            : rawNodes.Where(node => node.NodeType.Equals("server", StringComparison.OrdinalIgnoreCase)
                ? node.ReferenceId.HasValue && allowedServers.Contains(node.ReferenceId.Value)
                : node.NodeType.Equals("application", StringComparison.OrdinalIgnoreCase)
                    ? node.ReferenceId.HasValue && allowedMappings.Contains(node.ReferenceId.Value)
                    : false).Select(x => x.Id).ToHashSet();
        var layoutContextIds = grantedNodeIds.ToHashSet();
        foreach (var id in grantedNodeIds)
        {
            var cursor = rawById[id].ParentNodeId;
            while (cursor.HasValue && layoutContextIds.Add(cursor.Value) && rawById.TryGetValue(cursor.Value, out var parent))
            {
                cursor = parent.ParentNodeId;
            }
        }
        var nodes = rawNodes.Where(x => layoutContextIds.Contains(x.Id)).ToList();
        foreach (var node in nodes.Where(x => x.ParentNodeId.HasValue && !layoutContextIds.Contains(x.ParentNodeId.Value))) node.ParentNodeId = null;
        var opaqueSalt = $"{_currentUser.UserId}:{scope.OwnerUserId}";
        if (scope.EffectivePermission != LabelEffectivePermission.Owner)
        {
            var restrictedContainers = layoutContextIds.Except(grantedNodeIds)
                .ToDictionary(id => id, id => OpaqueId(opaqueSalt, id));
            foreach (var node in nodes)
            {
                if (node.ParentNodeId.HasValue && restrictedContainers.TryGetValue(node.ParentNodeId.Value, out var opaqueParent))
                    node.ParentNodeId = opaqueParent;
                if (!restrictedContainers.TryGetValue(node.Id, out var opaqueId)) continue;
                node.Id = opaqueId;
                node.Label = "Restricted Container";
                node.ReferenceId = null;
                node.X = 0;
                node.Y = 0;
                node.Width = null;
                node.Height = null;
                node.IsRestricted = true;
            }
        }
        var rawEdges = await _context.TopologyEdges.AsNoTracking()
            .IgnoreQueryFilters()
            .Where(edge => edge.OwnerUserId == scope.OwnerUserId)
            .OrderBy(edge => edge.Id)
            .Select(edge => new TopologyEdgeDto
            {
                Id = edge.Id,
                SourceNodeId = edge.SourceNodeId,
                TargetNodeId = edge.TargetNodeId,
                SourceHandle = edge.SourceHandle,
                TargetHandle = edge.TargetHandle,
                EdgeType = edge.EdgeType,
                Label = edge.Label,
                ReferenceId = edge.ReferenceId
            }).ToListAsync();
        var edges = new List<TopologyEdgeDto>();
        foreach (var edge in rawEdges.Where(x => grantedNodeIds.Contains(x.SourceNodeId) || grantedNodeIds.Contains(x.TargetNodeId)))
        {
            var sourceVisible = grantedNodeIds.Contains(edge.SourceNodeId);
            var targetVisible = grantedNodeIds.Contains(edge.TargetNodeId);
            if (!sourceVisible)
            {
                var opaque = OpaqueId(opaqueSalt, edge.SourceNodeId);
                nodes.Add(Restricted(opaque));
                edge.SourceNodeId = opaque;
                edge.Id = OpaqueId(opaqueSalt, edge.Id);
                edge.ReferenceId = null;
            }
            if (!targetVisible)
            {
                var opaque = OpaqueId(opaqueSalt, edge.TargetNodeId);
                nodes.Add(Restricted(opaque));
                edge.TargetNodeId = opaque;
                edge.Id = OpaqueId(opaqueSalt, edge.Id);
                edge.ReferenceId = null;
            }
            if (!sourceVisible || !targetVisible)
            {
                edge.SourceHandle = string.Empty;
                edge.TargetHandle = string.Empty;
                edge.EdgeType = "restricted";
                edge.Label = string.Empty;
                edge.ReferenceId = null;
            }
            edges.Add(edge);
        }
        nodes = nodes.DistinctBy(x => x.Id).ToList();
        var result = new TopologyStateDto { Version = topologyVersion, Nodes = nodes, Edges = edges };
        if (transaction is not null) await transaction.CommitAsync();
        return result;
    }

    private static TopologyNodeDto Restricted(Guid id) => new() { Id = id, NodeType = "restricted", Label = "External Resource (Restricted)", IsRestricted = true };
    private static Guid OpaqueId(string userId, Guid value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}:{value:N}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private async Task<OwnerCatalogState> LockOwnerStateAsync(string ownerUserId)
    {
        if (_context.Database.IsRelational())
        {
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO owner_catalog_states (owner_user_id, topology_version, updated_at) VALUES ({ownerUserId}, 0, CURRENT_TIMESTAMP) ON CONFLICT (owner_user_id) DO NOTHING");
            return await _context.OwnerCatalogStates.FromSqlInterpolated(
                    $"SELECT * FROM owner_catalog_states WHERE owner_user_id = {ownerUserId} FOR UPDATE")
                .SingleAsync();
        }
        var existing = await _context.OwnerCatalogStates.SingleOrDefaultAsync(item => item.OwnerUserId == ownerUserId);
        if (existing is not null) return existing;
        existing = new OwnerCatalogState { OwnerUserId = ownerUserId };
        _context.OwnerCatalogStates.Add(existing);
        return existing;
    }

    public async Task<TopologyStateStatus> SaveTopologyStateAsync(SaveTopologyStateDto state)
    {
        if (state?.Version is null || state.Nodes is null || state.Edges is null || state.Dependencies is null ||
            state.Nodes.Any(item => item is null) || state.Edges.Any(item => item is null) ||
            state.Dependencies.Any(item => item is null))
            return TopologyStateStatus.InvalidRequest;
        await using var transaction = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted)
            : null;
        try
        {
            if (string.IsNullOrWhiteSpace(_currentUser.UserId))
                return TopologyStateStatus.Forbidden;
            var ownerUserId = _currentUser.UserId!;
            var ownerState = await LockOwnerStateAsync(ownerUserId);
            if (ownerState.TopologyVersion != state.Version.Value)
                return TopologyStateStatus.Conflict;

            var validation = await ValidateStateAsync(state, ownerUserId);
            if (validation != TopologyStateStatus.Success)
                return validation;

            var existingNodes = await _context.TopologyNodes.IgnoreQueryFilters()
                .Where(n => n.OwnerUserId == ownerUserId)
                .ToDictionaryAsync(n => n.Id);
            foreach (var nodeDto in state.Nodes)
            {
                if (existingNodes.TryGetValue(nodeDto.Id, out var existingNode))
                {
                    existingNode.NodeType = nodeDto.NodeType;
                    existingNode.Label = nodeDto.Label;
                    existingNode.X = nodeDto.X;
                    existingNode.Y = nodeDto.Y;
                    existingNode.Width = nodeDto.Width;
                    existingNode.Height = nodeDto.Height;
                    existingNode.ParentNodeId = nodeDto.ParentNodeId;
                    existingNode.ReferenceId = nodeDto.ReferenceId;
                    _context.TopologyNodes.Update(existingNode);
                }
                else
                {
                    var newNode = new TopologyNode
                    {
                        Id = nodeDto.Id,
                        OwnerUserId = ownerUserId,
                        NodeType = nodeDto.NodeType,
                        Label = nodeDto.Label,
                        X = nodeDto.X,
                        Y = nodeDto.Y,
                        Width = nodeDto.Width,
                        Height = nodeDto.Height,
                        ParentNodeId = nodeDto.ParentNodeId,
                        ReferenceId = nodeDto.ReferenceId
                    };
                    _context.TopologyNodes.Add(newNode);
                }
            }

            var incomingIds = state.Nodes.Select(n => n.Id).ToHashSet();
            var nodesToDelete = existingNodes.Values.Where(n => !incomingIds.Contains(n.Id));

            var existingEdges = await _context.TopologyEdges.IgnoreQueryFilters()
                .Where(edge => edge.OwnerUserId == ownerUserId)
                .ToDictionaryAsync(edge => edge.Id);
            var persistedEdges = new Dictionary<Guid, TopologyEdge>();
            foreach (var edgeDto in state.Edges)
            {
                if (!existingEdges.TryGetValue(edgeDto.Id, out var edge))
                {
                    edge = new TopologyEdge { Id = edgeDto.Id, OwnerUserId = ownerUserId };
                    _context.TopologyEdges.Add(edge);
                }

                edge.SourceNodeId = edgeDto.SourceNodeId;
                edge.TargetNodeId = edgeDto.TargetNodeId;
                edge.SourceHandle = edgeDto.SourceHandle;
                edge.TargetHandle = edgeDto.TargetHandle;
                edge.EdgeType = edgeDto.EdgeType;
                edge.Label = edgeDto.Label;
                edge.ReferenceId = edgeDto.ReferenceId;
                persistedEdges.Add(edge.Id, edge);
            }

            var incomingEdgeIds = state.Edges.Select(edge => edge.Id).ToHashSet();
            _context.TopologyEdges.RemoveRange(existingEdges.Values.Where(edge => !incomingEdgeIds.Contains(edge.Id)));
            _context.TopologyNodes.RemoveRange(nodesToDelete);

            var dependencyValidation = await ValidateAndApplyDependenciesAsync(state, persistedEdges, ownerUserId);
            if (dependencyValidation != TopologyStateStatus.Success)
                return dependencyValidation;

            ownerState.TopologyVersion++;
            ownerState.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            if (transaction is not null) await transaction.CommitAsync();
            return TopologyStateStatus.Success;
        }
        catch (Exception)
        {
            if (transaction is not null) await transaction.RollbackAsync();
            throw;
        }
    }

    private async Task<TopologyStateStatus> ValidateAndApplyDependenciesAsync(
        SaveTopologyStateDto state,
        IReadOnlyDictionary<Guid, TopologyEdge> persistedEdges,
        string ownerUserId)
    {
        var payload = state.Dependencies;
        if (payload is null || payload.Any(item => item.SourceAppId == Guid.Empty))
            return TopologyStateStatus.InvalidDependency;
        // Exactly one destination per item: an internal deployment pair, or an external service.
        if (payload.Any(item => !HasExactlyOneDestination(item)))
            return TopologyStateStatus.InvalidDependency;
        if (payload.Any(item => item.DestAppId is not null && item.SourceAppId == item.DestAppId.Value))
            return TopologyStateStatus.InvalidDependency;
        var keys = payload.Select(DependencyKey).ToArray();
        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
            return TopologyStateStatus.InvalidDependency;

        var appIds = payload
            .SelectMany(item => item.DestAppId is null
                ? new[] { item.SourceAppId }
                : new[] { item.SourceAppId, item.DestAppId.Value })
            .Distinct()
            .ToArray();
        var validAppCount = await _context.Applications.IgnoreQueryFilters()
            .CountAsync(item => item.OwnerUserId == ownerUserId &&
                                appIds.Contains(item.Id));
        if (validAppCount != appIds.Length) return TopologyStateStatus.InvalidDependency;

        var externalIds = payload
            .Where(item => item.ExternalServiceId is not null)
            .Select(item => item.ExternalServiceId!.Value)
            .Distinct()
            .ToArray();
        if (externalIds.Length > 0)
        {
            var ownedExternalCount = await _context.ExternalServices.IgnoreQueryFilters()
                .CountAsync(item => item.OwnerUserId == ownerUserId && externalIds.Contains(item.Id));
            if (ownedExternalCount != externalIds.Length) return TopologyStateStatus.InvalidDependency;
        }

        var destinationPortIds = payload
            .Where(item => item.DestinationPortMappingId is not null)
            .Select(item => item.DestinationPortMappingId!.Value)
            .Distinct()
            .ToArray();
        var destinationPorts = await _context.PortMappings.IgnoreQueryFilters()
            .Where(item => item.OwnerUserId == ownerUserId &&
                           destinationPortIds.Contains(item.Id))
            .Select(item => new { item.Id, item.AppId })
            .ToDictionaryAsync(item => item.Id, item => item.AppId);
        if (destinationPorts.Count != destinationPortIds.Length)
            return TopologyStateStatus.InvalidDependency;
        if (payload.Any(item => item.DestinationPortMappingId is not null &&
                                destinationPorts[item.DestinationPortMappingId.Value] != item.DestAppId))
            return TopologyStateStatus.InvalidDependency;

        var existing = await _context.AppDependencies.IgnoreQueryFilters()
            .Where(item => item.OwnerUserId == ownerUserId).ToListAsync();
        var desiredKeys = keys.ToHashSet(StringComparer.Ordinal);
        var referencedIds = state.Edges!.Where(edge => edge.ReferenceId.HasValue)
            .Select(edge => edge.ReferenceId!.Value).ToHashSet();
        if (existing.Where(item => referencedIds.Contains(item.Id)).Any(item => !desiredKeys.Contains(DependencyKey(item))))
            return TopologyStateStatus.InvalidDependency;
        var canonicalExisting = existing.GroupBy(DependencyKey).ToDictionary(
            group => group.Key,
            group => group.OrderByDescending(item => referencedIds.Contains(item.Id)).First());
        _context.AppDependencies.RemoveRange(existing.Where(item =>
            !desiredKeys.Contains(DependencyKey(item)) || canonicalExisting[DependencyKey(item)].Id != item.Id));
        var additions = payload
            .Where(item => !canonicalExisting.ContainsKey(DependencyKey(item)))
            .Select(item => new AppDependency
            {
                Id = Guid.NewGuid(),
                OwnerUserId = ownerUserId,
                SourceAppId = item.SourceAppId,
                DestAppId = item.DestAppId,
                DestPortId = item.DestinationPortMappingId,
                ExternalServiceId = item.ExternalServiceId,
                ConnectionType = "Manual",
                CreatedAt = DateTime.UtcNow
            }).ToList();
        await _context.AppDependencies.AddRangeAsync(additions);

        var canonicalByKey = canonicalExisting.Values.Concat(additions)
            .ToDictionary(DependencyKey, StringComparer.Ordinal);
        var nodeById = state.Nodes!.ToDictionary(item => item.Id);
        var deploymentIds = nodeById.Values
            .Where(item => item.NodeType.Equals("application", StringComparison.OrdinalIgnoreCase) && item.ReferenceId.HasValue)
            .Select(item => item.ReferenceId!.Value).Distinct().ToArray();
        var deploymentApps = await _context.PortMappings.IgnoreQueryFilters()
            .Where(item => item.OwnerUserId == ownerUserId &&
                           deploymentIds.Contains(item.Id))
            .Select(item => new { item.Id, item.AppId })
            .ToDictionaryAsync(item => item.Id, item => item.AppId);
        var assignedDependencyIds = new HashSet<Guid>();
        foreach (var edge in state.Edges!)
        {
            var source = nodeById[edge.SourceNodeId];
            var target = nodeById[edge.TargetNodeId];
            if (!source.NodeType.Equals("application", StringComparison.OrdinalIgnoreCase) ||
                !target.NodeType.Equals("application", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!source.ReferenceId.HasValue || !target.ReferenceId.HasValue ||
                !deploymentApps.TryGetValue(source.ReferenceId.Value, out var sourceAppId) ||
                !deploymentApps.TryGetValue(target.ReferenceId.Value, out var targetAppId))
                return TopologyStateStatus.InvalidDependency;
            var key = $"{sourceAppId:N}|{targetAppId:N}|{target.ReferenceId.Value:N}";
            if (!canonicalByKey.TryGetValue(key, out var dependency))
                return TopologyStateStatus.InvalidDependency;
            if (!assignedDependencyIds.Add(dependency.Id))
                return TopologyStateStatus.InvalidReference;
            persistedEdges[edge.Id].ReferenceId = dependency.Id;
        }
        return TopologyStateStatus.Success;
    }

    private static string DependencyKey(DependencyItemDto item) =>
        item.ExternalServiceId is { } externalId
            ? $"{item.SourceAppId:N}|ext|{externalId:N}"
            : $"{item.SourceAppId:N}|{item.DestAppId:N}|{item.DestinationPortMappingId:N}";

    private static string DependencyKey(AppDependency item) =>
        item.ExternalServiceId is { } externalId
            ? $"{item.SourceAppId:N}|ext|{externalId:N}"
            : $"{item.SourceAppId:N}|{item.DestAppId:N}|{item.DestPortId:N}";

    /// <summary>
    /// A dependency must point at exactly one destination: an internal deployment
    /// (app + port) or an external service. Both or neither is invalid.
    /// </summary>
    private static bool HasExactlyOneDestination(DependencyItemDto item)
    {
        var internalDestination = item.DestAppId is not null || item.DestinationPortMappingId is not null;
        var externalDestination = item.ExternalServiceId is not null;
        if (internalDestination == externalDestination) return false;
        if (internalDestination)
            return item.DestAppId is not null
                && item.DestinationPortMappingId is not null
                && item.DestAppId.Value != Guid.Empty
                && item.DestinationPortMappingId.Value != Guid.Empty;
        return item.ExternalServiceId!.Value != Guid.Empty;
    }

    private async Task<TopologyStateStatus> ValidateStateAsync(SaveTopologyStateDto? state, string ownerUserId)
    {
        if (state?.Nodes is null || state.Edges is null)
            return TopologyStateStatus.InvalidRequest;

        if (state.Nodes.Any(node => node.Id == Guid.Empty) ||
            state.Edges.Any(edge => edge.Id == Guid.Empty) ||
            state.Nodes.Select(node => node.Id).Distinct().Count() != state.Nodes.Count ||
            state.Edges.Select(edge => edge.Id).Distinct().Count() != state.Edges.Count ||
            state.Nodes.Select(node => node.Id).Intersect(state.Edges.Select(edge => edge.Id)).Any())
            return TopologyStateStatus.DuplicateId;

        var incomingNodeIds = state.Nodes.Select(item => item.Id).ToArray();
        var incomingEdgeIds = state.Edges.Select(item => item.Id).ToArray();
        var foreignNodeIdExists = await _context.TopologyNodes.IgnoreQueryFilters().AsNoTracking().AnyAsync(item =>
            incomingNodeIds.Contains(item.Id) &&
            item.OwnerUserId != ownerUserId);
        var foreignEdgeIdExists = await _context.TopologyEdges.IgnoreQueryFilters().AsNoTracking().AnyAsync(item =>
            incomingEdgeIds.Contains(item.Id) &&
            item.OwnerUserId != ownerUserId);
        if (foreignNodeIdExists || foreignEdgeIdExists)
            return TopologyStateStatus.Forbidden;

        var selectedExistingEdgeIds = await _context.TopologyEdges.IgnoreQueryFilters().AsNoTracking()
            .Where(item => incomingEdgeIds.Contains(item.Id) && item.OwnerUserId == ownerUserId)
            .Select(item => item.Id)
            .ToListAsync();
        var nodeCrossTableCollision = await _context.TopologyEdges.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(item => incomingNodeIds.Contains(item.Id)) ||
            await _context.AppDependencies.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(item => incomingNodeIds.Contains(item.Id));
        var edgeNodeCollision = await _context.TopologyNodes.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(item => incomingEdgeIds.Contains(item.Id));
        var newEdgeDependencyCollision = await _context.AppDependencies.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(item => incomingEdgeIds.Contains(item.Id) && !selectedExistingEdgeIds.Contains(item.Id));
        if (nodeCrossTableCollision || edgeNodeCollision || newEdgeDependencyCollision)
            return TopologyStateStatus.DuplicateId;

        var supportedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "frame", "group", "server", "application", "external"
        };
        if (state.Nodes.Any(node =>
                !supportedTypes.Contains(node.NodeType) ||
                !double.IsFinite(node.X) || !double.IsFinite(node.Y) ||
                (node.Width.HasValue && (!double.IsFinite(node.Width.Value) || node.Width <= 0)) ||
                (node.Height.HasValue && (!double.IsFinite(node.Height.Value) || node.Height <= 0))))
            return TopologyStateStatus.InvalidRequest;

        var byId = state.Nodes.ToDictionary(node => node.Id);
        foreach (var node in state.Nodes)
        {
            if (!node.ParentNodeId.HasValue)
                continue;
            if (node.ParentNodeId == node.Id || !byId.TryGetValue(node.ParentNodeId.Value, out var parent) ||
                !IsValidParent(node.NodeType, parent.NodeType))
                return TopologyStateStatus.InvalidParent;

            var seen = new HashSet<Guid> { node.Id };
            var cursor = parent;
            while (cursor.ParentNodeId.HasValue)
            {
                if (!seen.Add(cursor.Id) || !byId.TryGetValue(cursor.ParentNodeId.Value, out cursor!))
                    return TopologyStateStatus.InvalidParent;
            }
        }

        var serverReferences = state.Nodes
            .Where(node => node.NodeType.Equals("server", StringComparison.OrdinalIgnoreCase))
            .Select(node => node.ReferenceId).ToArray();
        var deploymentReferences = state.Nodes
            .Where(node => node.NodeType.Equals("application", StringComparison.OrdinalIgnoreCase))
            .Select(node => node.ReferenceId).ToArray();
        var externalReferences = state.Nodes
            .Where(node => node.NodeType.Equals("external", StringComparison.OrdinalIgnoreCase))
            .Select(node => node.ReferenceId).ToArray();
        if (serverReferences.Any(reference => !reference.HasValue || reference == Guid.Empty) ||
            deploymentReferences.Any(reference => !reference.HasValue || reference == Guid.Empty) ||
            externalReferences.Any(reference => !reference.HasValue || reference == Guid.Empty) ||
            serverReferences.Where(reference => reference.HasValue).Distinct().Count() != serverReferences.Length ||
            deploymentReferences.Where(reference => reference.HasValue).Distinct().Count() != deploymentReferences.Length ||
            externalReferences.Where(reference => reference.HasValue).Distinct().Count() != externalReferences.Length ||
            state.Nodes.Any(node =>
                (node.NodeType.Equals("frame", StringComparison.OrdinalIgnoreCase) ||
                 node.NodeType.Equals("group", StringComparison.OrdinalIgnoreCase)) && node.ReferenceId.HasValue))
            return TopologyStateStatus.InvalidReference;

        if (externalReferences.Length > 0)
        {
            // An external node may only reference a service this owner recorded.
            var ownedExternalIds = await _context.ExternalServices.IgnoreQueryFilters()
                .Where(service => service.OwnerUserId == ownerUserId &&
                                  externalReferences.Contains(service.Id))
                .Select(service => service.Id).ToListAsync();
            if (ownedExternalIds.Count != externalReferences.Length)
                return TopologyStateStatus.InvalidReference;
        }

        var serverIds = await _context.Servers.IgnoreQueryFilters()
            .Where(server => server.OwnerUserId == ownerUserId &&
                             serverReferences.Contains(server.Id))
            .Select(server => server.Id).ToListAsync();
        var mappings = await _context.PortMappings.IgnoreQueryFilters()
            .Where(mapping => mapping.OwnerUserId == ownerUserId &&
                              deploymentReferences.Contains(mapping.Id))
            .Select(mapping => new { mapping.Id, mapping.ServerId, mapping.AppId })
            .ToDictionaryAsync(mapping => mapping.Id);
        if (serverIds.Count != serverReferences.Length || mappings.Count != deploymentReferences.Length)
            return TopologyStateStatus.InvalidReference;

        foreach (var applicationNode in state.Nodes.Where(node =>
                     node.NodeType.Equals("application", StringComparison.OrdinalIgnoreCase) &&
                     node.ParentNodeId.HasValue))
        {
            var parent = byId[applicationNode.ParentNodeId!.Value];
            if (parent.NodeType.Equals("server", StringComparison.OrdinalIgnoreCase) &&
                (!parent.ReferenceId.HasValue ||
                 mappings[applicationNode.ReferenceId!.Value].ServerId != parent.ReferenceId.Value))
                return TopologyStateStatus.InvalidParent;
        }

        var edgeKeys = new HashSet<string>(StringComparer.Ordinal);
        var dependencyReferences = new List<Guid>();
        foreach (var edge in state.Edges)
        {
            if (edge.SourceNodeId == Guid.Empty || edge.TargetNodeId == Guid.Empty ||
                edge.SourceNodeId == edge.TargetNodeId ||
                !byId.ContainsKey(edge.SourceNodeId) || !byId.ContainsKey(edge.TargetNodeId))
                return TopologyStateStatus.InvalidEdge;
            var key = $"{edge.SourceNodeId:N}|{edge.TargetNodeId:N}|{edge.SourceHandle}|{edge.TargetHandle}";
            if (!edgeKeys.Add(key))
                return TopologyStateStatus.InvalidEdge;
            if (edge.ReferenceId.HasValue)
                dependencyReferences.Add(edge.ReferenceId.Value);
        }

        if (dependencyReferences.Count > 0)
        {
            if (dependencyReferences.Distinct().Count() != dependencyReferences.Count)
                return TopologyStateStatus.InvalidReference;
            var found = await _context.AppDependencies.IgnoreQueryFilters()
                .Where(dependency => dependency.OwnerUserId == ownerUserId &&
                                     dependencyReferences.Contains(dependency.Id))
                .Select(dependency => new
                {
                    dependency.Id,
                    dependency.SourceAppId,
                    dependency.DestAppId,
                    dependency.DestPortId
                }).ToDictionaryAsync(dependency => dependency.Id);
            if (found.Count != dependencyReferences.Count)
                return TopologyStateStatus.InvalidReference;
            foreach (var edge in state.Edges.Where(edge => edge.ReferenceId.HasValue))
            {
                var source = byId[edge.SourceNodeId];
                var target = byId[edge.TargetNodeId];
                if (!source.NodeType.Equals("application", StringComparison.OrdinalIgnoreCase) ||
                    !target.NodeType.Equals("application", StringComparison.OrdinalIgnoreCase) ||
                    !source.ReferenceId.HasValue || !target.ReferenceId.HasValue ||
                    !mappings.TryGetValue(source.ReferenceId.Value, out var sourceMapping) ||
                    !mappings.TryGetValue(target.ReferenceId.Value, out var targetMapping))
                    return TopologyStateStatus.InvalidReference;
                var dependency = found[edge.ReferenceId!.Value];
                if (dependency.SourceAppId != sourceMapping.AppId ||
                    dependency.DestAppId != targetMapping.AppId ||
                    dependency.DestPortId != targetMapping.Id)
                    return TopologyStateStatus.InvalidReference;
            }
        }

        return TopologyStateStatus.Success;
    }

    private static bool IsValidParent(string nodeType, string parentType)
    {
        if (nodeType.Equals("frame", StringComparison.OrdinalIgnoreCase))
            return false;
        if (nodeType.Equals("group", StringComparison.OrdinalIgnoreCase) ||
            nodeType.Equals("server", StringComparison.OrdinalIgnoreCase))
            return parentType.Equals("frame", StringComparison.OrdinalIgnoreCase) ||
                   parentType.Equals("group", StringComparison.OrdinalIgnoreCase);
        return parentType.Equals("frame", StringComparison.OrdinalIgnoreCase) ||
               parentType.Equals("group", StringComparison.OrdinalIgnoreCase) ||
               parentType.Equals("server", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IEnumerable<TopologyTreeDto>> GetTopologyTreeAsync(Guid? datacenterId = null, int skip = 0, int take = 100, List<string>? labels = null, string? ownerUserId = null)
    {
        var scope = await ResolveReadScopeAsync(ownerUserId);
        if (scope is null) return [];
        var allowedServers = scope.ReadableServerIds;
        var allowedApps = scope.ReadableApplicationIds;
        var sharedLabelIds = await SharedLabelIdsAsync(scope);
        var labelFilter = labels is { Count: > 0 } ? labels : null;
        var query = _context.Datacenters.IgnoreQueryFilters()
            .Include(d => d.Servers)
                .ThenInclude(s => s.PortMappings)
                    .ThenInclude(pm => pm.Application)
            .Include(d => d.Servers)
                .ThenInclude(s => s.Labels)
            .AsSplitQuery()
            .AsNoTracking()
            .Where(d => d.OwnerUserId == scope.OwnerUserId &&
                        d.Servers.Any(s => allowedServers.Contains(s.Id)));

        if (datacenterId.HasValue && datacenterId.Value != Guid.Empty)
        {
            query = query.Where(d => d.Id == datacenterId.Value);
        }

        if (labelFilter is not null)
        {
            // A datacenter takes a page slot only through a server the caller may read that matches
            // the filter on a label the caller may see; every condition sits in one Any, so a
            // datacenter cannot come back with an empty server list.
            var requested = labelFilter;
            if (sharedLabelIds is null)
            {
                query = query.Where(d => d.Servers.Any(s => allowedServers.Contains(s.Id) && s.Labels.Any(l =>
                    requested.Contains(l.Key) || requested.Contains(l.Value) || requested.Contains(l.Key + ":" + l.Value))));
            }
            else
            {
                var visibleLabelIds = sharedLabelIds;
                query = query.Where(d => d.Servers.Any(s => allowedServers.Contains(s.Id) && s.Labels.Any(l =>
                    visibleLabelIds.Contains(l.Id) &&
                    (requested.Contains(l.Key) || requested.Contains(l.Value) || requested.Contains(l.Key + ":" + l.Value)))));
            }
        }

        var datacenters = await query
            .OrderBy(d => d.Name)
            .ThenBy(d => d.Id)
            .Skip(skip)
            .Take(take)
            .ToListAsync();

        return datacenters.Select(d => new TopologyTreeDto
        {
            Id = d.Id,
            Name = d.Name,
            Location = d.Location,
            Servers = d.Servers
                .Where(s => allowedServers.Contains(s.Id) && (labelFilter is null || s.Labels.Any(l =>
                    (sharedLabelIds is null || sharedLabelIds.Contains(l.Id)) &&
                    (labelFilter.Contains(l.Key) || labelFilter.Contains(l.Value) || labelFilter.Contains(l.Key + ":" + l.Value)))))
                .Select(s => new ServerNodeDto
                {
                    Id = s.Id,
                    ServerId = s.Id,
                    Hostname = s.Hostname,
                    IpAddress = s.IpAddress,
                    Labels = VisibleLabels(s.Labels, sharedLabelIds).Select(l => new LabelDto
                    {
                        Key = l.Key,
                        Value = l.Value
                    }).ToList(),
                    Applications = s.PortMappings.Where(pm => allowedApps.Contains(pm.AppId)).Select(pm => new ApplicationNodeDto
                    {
                        Id = pm.Id,
                        AppId = pm.AppId,
                        ServerId = pm.ServerId,
                        Name = pm.Application!.AppName,
                        PortMappingId = pm.Id,
                        Port = pm.PortNumber,
                        Protocol = pm.Protocol
                    }).ToList()
                }).ToList()
        });
    }

    public async Task<DependencyMapDto> GetDependencyMapAsync(string? environment = null, Guid? datacenterId = null, List<string>? labels = null, string? ownerUserId = null, IReadOnlyCollection<Guid>? labelIds = null)
    {
        var scope = await ResolveReadScopeAsync(ownerUserId);
        if (scope is null) return new();
        var allowedServers = scope.ReadableServerIds;
        var allowedApps = scope.ReadableApplicationIds;
        var sharedLabelIds = await SharedLabelIdsAsync(scope);
        var serverQuery = _context.Servers.IgnoreQueryFilters()
            .Include(s => s.PortMappings)
                .ThenInclude(pm => pm.Application)
            .Include(s => s.Labels)
            .AsSplitQuery()
            .AsNoTracking()
            .Where(s => s.OwnerUserId == scope.OwnerUserId &&
                        allowedServers.Contains(s.Id));

        if (!string.IsNullOrWhiteSpace(environment))
        {
            serverQuery = serverQuery.Where(s => s.Environment == environment);
        }

        if (datacenterId.HasValue && datacenterId.Value != Guid.Empty)
        {
            serverQuery = serverQuery.Where(s => s.DatacenterId == datacenterId.Value);
        }

        if (labels != null && labels.Any())
        {
            var requested = labels;
            if (sharedLabelIds is null)
            {
                serverQuery = serverQuery.Where(s => s.Labels.Any(l =>
                    requested.Contains(l.Key) || requested.Contains(l.Value) || requested.Contains(l.Key + ":" + l.Value)));
            }
            else
            {
                var visibleLabelIds = sharedLabelIds;
                serverQuery = serverQuery.Where(s => s.Labels.Any(l => visibleLabelIds.Contains(l.Id) &&
                    (requested.Contains(l.Key) || requested.Contains(l.Value) || requested.Contains(l.Key + ":" + l.Value))));
            }
        }

        var requestedLabelIds = LabelIdFilter.Normalize(labelIds);
        if (requestedLabelIds is not null)
        {
            // Same cut as the `labels` filter above, made on the label identity: a server is
            // selected when it carries one of the ids and that label takes part in this read.
            if (sharedLabelIds is not null)
            {
                var visibleLabelIds = sharedLabelIds;
                serverQuery = serverQuery.Where(s => s.Labels.Any(label =>
                    requestedLabelIds.Contains(label.Id) && visibleLabelIds.Contains(label.Id)));
            }
            else
            {
                var filterableLabelIds = FilterableLabelIds(scope);
                serverQuery = serverQuery.Where(s => s.Labels.Any(label =>
                    requestedLabelIds.Contains(label.Id) && filterableLabelIds.Contains(label.Id)));
            }
        }

        var servers = await serverQuery.ToListAsync();

        // A dependency has exactly one destination. Internal rows carry the app/port pair;
        // external rows carry only ExternalServiceId, so they must be queried separately
        // and their ports are intentionally null rather than defaulted to Guid.Empty.
        var internalConnections = await _context.AppDependencies.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(ad => ad.OwnerUserId == scope.OwnerUserId &&
                         ad.DestAppId != null && ad.DestPortId != null &&
                         (allowedApps.Contains(ad.SourceAppId) ||
                          allowedApps.Contains(ad.DestAppId.Value)))
            .Select(ad => new ConnectionDto
            {
                Id = ad.Id,
                SourceAppId = ad.SourceAppId,
                TargetAppId = ad.DestAppId!.Value,
                DestinationPortMappingId = ad.DestPortId!.Value,
                DestinationServerId = ad.DestinationPort!.ServerId,
                ConnectionType = ad.ConnectionType
            })
            .ToListAsync();

        var externalConnections = await _context.AppDependencies.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(ad => ad.OwnerUserId == scope.OwnerUserId &&
                         ad.ExternalServiceId != null &&
                         allowedApps.Contains(ad.SourceAppId))
            .Select(ad => new ConnectionDto
            {
                Id = ad.Id,
                SourceAppId = ad.SourceAppId,
                TargetAppId = null,
                DestinationPortMappingId = null,
                DestinationServerId = null,
                ExternalServiceId = ad.ExternalServiceId!.Value,
                ConnectionType = ad.ConnectionType
            })
            .ToListAsync();

        var connections = internalConnections.Concat(externalConnections).ToList();

        var externalServiceIds = externalConnections
            .Select(connection => connection.ExternalServiceId!.Value)
            .Distinct()
            .ToArray();
        var externalServices = externalServiceIds.Length == 0
            ? new List<ExternalServiceNodeDto>()
            : await _context.ExternalServices.IgnoreQueryFilters().AsNoTracking()
                .Where(service => service.OwnerUserId == scope.OwnerUserId &&
                                  externalServiceIds.Contains(service.Id) &&
                                  // A third-party service belongs to an environment just like a
                                  // server does. Without this the canvas kept showing a Staging
                                  // service after the operator filtered to Production, which is
                                  // the one filter that carries meaning for an external system:
                                  // datacenter and labels describe our own infrastructure.
                                  (string.IsNullOrWhiteSpace(environment) || service.Environment == environment))
                .Select(service => new ExternalServiceNodeDto(
                    service.Id,
                    service.Name,
                    service.Kind,
                    service.Provider,
                    service.Endpoint,
                    service.Protocol,
                    service.Port,
                    service.Environment,
                    _context.AppDependencies.IgnoreQueryFilters()
                        .Count(ad => ad.OwnerUserId == scope.OwnerUserId &&
                                     ad.ExternalServiceId == service.Id)))
                .ToListAsync();

        var sourceAppIds = connections.Select(connection => connection.SourceAppId).Distinct().ToArray();
        var sourceDeploymentServers = await _context.PortMappings.IgnoreQueryFilters().AsNoTracking()
            .Where(mapping => mapping.OwnerUserId == scope.OwnerUserId &&
                              sourceAppIds.Contains(mapping.AppId) &&
                              allowedServers.Contains(mapping.ServerId))
            .Select(mapping => new { mapping.Id, mapping.AppId, mapping.ServerId })
            .ToListAsync();
        var selectedSourceServerByApp = sourceDeploymentServers
            .GroupBy(mapping => mapping.AppId)
            .ToDictionary(group => group.Key, group => group.OrderBy(mapping => mapping.Id).First().ServerId);
        foreach (var connection in connections)
        {
            // An external destination is always editable by the source's owner: there is no
            // separate destination deployment to check, and the API validates ownership on sync.
            if (connection.ExternalServiceId is not null)
            {
                connection.CanEdit =
                    scope.EditableApplicationIds.Contains(connection.SourceAppId) &&
                    selectedSourceServerByApp.ContainsKey(connection.SourceAppId);
                continue;
            }

            connection.CanEdit = scope.EditableApplicationIds.Contains(connection.SourceAppId) &&
                                 scope.EditableApplicationIds.Contains(connection.TargetAppId!.Value) &&
                                 scope.EditableServerIds.Contains(connection.DestinationServerId!.Value) &&
                                 selectedSourceServerByApp.TryGetValue(connection.SourceAppId, out var sourceServerId) &&
                                 scope.EditableServerIds.Contains(sourceServerId);
        }

        var restrictedNodes = new Dictionary<Guid, RestrictedDependencyNodeDto>();
        if (scope.EffectivePermission != LabelEffectivePermission.Owner)
        {
            foreach (var connection in connections)
            {
                // External destinations are owner-scoped rows already filtered above, so they
                // cannot leak another user's infrastructure and need no restriction pass.
                if (connection.ExternalServiceId is not null) continue;

                var sourceVisible = allowedApps.Contains(connection.SourceAppId);
                var targetVisible = allowedApps.Contains(connection.TargetAppId!.Value) &&
                                    allowedServers.Contains(connection.DestinationServerId!.Value);
                if (sourceVisible && targetVisible) continue;
                var salt = $"{_currentUser.UserId}:{scope.OwnerUserId}";
                if (!sourceVisible) { var opaque = OpaqueId(salt, connection.SourceAppId); restrictedNodes.TryAdd(opaque, new(opaque)); connection.SourceAppId = opaque; }
                if (!targetVisible)
                {
                    var opaqueApp = OpaqueId(salt, connection.TargetAppId!.Value);
                    restrictedNodes.TryAdd(opaqueApp, new(opaqueApp));
                    connection.TargetAppId = opaqueApp;
                    connection.DestinationServerId = OpaqueId(salt, connection.DestinationServerId!.Value);
                    connection.DestinationPortMappingId = OpaqueId(salt, connection.DestinationPortMappingId!.Value);
                }
                connection.Id = OpaqueId(salt, connection.Id);
                connection.ConnectionType = "Restricted";
                connection.IsRestricted = true;
            }
        }

        return new DependencyMapDto
        {
            Servers = servers.Select(s => new ServerNodeDto
            {
                Id = s.Id,
                ServerId = s.Id,
                Hostname = s.Hostname,
                IpAddress = s.IpAddress,
                CanEdit = scope.EditableServerIds.Contains(s.Id),
                Labels = VisibleLabels(s.Labels, sharedLabelIds).Select(l => new LabelDto
                {
                    Key = l.Key,
                    Value = l.Value
                }).ToList(),
                Applications = s.PortMappings.Where(pm => allowedApps.Contains(pm.AppId)).Select(pm => new ApplicationNodeDto
                {
                    Id = pm.Id,
                    AppId = pm.AppId,
                    ServerId = pm.ServerId,
                    Name = pm.Application!.AppName,
                    PortMappingId = pm.Id,
                    Port = pm.PortNumber,
                    Protocol = pm.Protocol,
                    CanEdit = scope.EditableApplicationIds.Contains(pm.AppId) &&
                              scope.EditableServerIds.Contains(pm.ServerId)
                }).ToList()
            }).ToList(),
            Connections = connections,
            ExternalServices = externalServices,
            RestrictedNodes = restrictedNodes.Values.ToList()
        };
    }

    public async Task<IEnumerable<ApplicationStatusDto>> GetApplicationStatusAsync(string? ownerUserId = null)
    {
        var scope = await ResolveReadScopeAsync(ownerUserId);
        if (scope is null) return [];
        var allowedApps = scope.ReadableApplicationIds;
        var ownedDependencies = _context.AppDependencies.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(item => item.OwnerUserId == scope.OwnerUserId);
        // DestAppId is null for external-service dependencies; they contribute no app id.
        var mappedAppIds = await ownedDependencies.Select(ad => ad.SourceAppId)
            .Union(ownedDependencies.Where(ad => ad.DestAppId != null).Select(ad => ad.DestAppId!.Value))
            .Distinct()
            .ToListAsync();

        return await _context.Applications.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(a => a.OwnerUserId == scope.OwnerUserId &&
                        allowedApps.Contains(a.Id))
            .Select(a => new ApplicationStatusDto
            {
                Id = a.Id,
                AppName = a.AppName,
                IsMapped = mappedAppIds.Contains(a.Id)
            })
            .ToListAsync();

    }

    private Task<OwnerGraphAccessDto?> ResolveReadScopeAsync(string? ownerUserId)
    {
        var actorUserId = _currentUser.UserId;
        if (string.IsNullOrWhiteSpace(actorUserId)) return Task.FromResult<OwnerGraphAccessDto?>(null);
        var selectedOwner = string.IsNullOrWhiteSpace(ownerUserId) ? actorUserId : ownerUserId.Trim();
        return _graphAccess.ResolveAsync(selectedOwner);
    }

    /// <summary>
    /// The label ids the map and the tree may use for this caller, read once per request. The
    /// owner's own graph needs no list: every label of the catalog takes part. A granted caller
    /// gets the labels of the live grants they hold, the same set the inventory lists show.
    /// </summary>
    private async Task<Guid[]?> SharedLabelIdsAsync(OwnerGraphAccessDto scope) =>
        scope.EffectivePermission == LabelEffectivePermission.Owner
            ? null
            : await FilterableLabelIds(scope).ToArrayAsync();

    /// <summary>
    /// The labels a server returns to this caller. The owner of the catalog gets every label; a
    /// granted caller gets only the labels shared with them, so a server kept readable through one
    /// shared label keeps that label and hides the rest.
    /// </summary>
    private static IEnumerable<Label> VisibleLabels(IEnumerable<Label> labels, Guid[]? sharedLabelIds) =>
        sharedLabelIds is null ? labels : labels.Where(label => sharedLabelIds.Contains(label.Id));

    /// <summary>
    /// The labels a labelIds filter may match on the map. The owner's own graph admits every label
    /// of the catalog; a granted view admits only the labels granted to the caller, so an ungranted
    /// id answers like an id that does not exist: no servers.
    /// </summary>
    private IQueryable<Guid> FilterableLabelIds(OwnerGraphAccessDto scope)
    {
        if (scope.EffectivePermission == LabelEffectivePermission.Owner)
            return _context.Labels.IgnoreQueryFilters().AsNoTracking()
                .Where(label => label.OwnerUserId == scope.OwnerUserId)
                .Select(label => label.Id);
        var actorUserId = _currentUser.UserId;
        var now = DateTime.UtcNow;
        // The same live grant the inventory lists read (GlobalCatalogRepository.ActiveGrants): a
        // revoked or expired grant and a share link grant are not grants of this caller.
        return _context.LabelGrants.IgnoreQueryFilters().AsNoTracking()
            .Where(grant => grant.OwnerUserId == scope.OwnerUserId &&
                            grant.GranteeUserId == actorUserId &&
                            grant.TokenHash == null &&
                            grant.RevokedAt == null &&
                            (grant.ExpiresAt == null || grant.ExpiresAt > now) &&
                            grant.Label != null &&
                            grant.Label.OwnerUserId == grant.OwnerUserId)
            .Select(grant => grant.LabelId);
    }

}
