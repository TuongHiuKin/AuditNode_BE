using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AuditNode.Infrastructure.Services;

/// <summary>
/// Moves several deployments to another server in one transaction, or none of them. The preview and the
/// move read the same item list: each item names a port mapping and optionally the port it should take
/// on the target server; a conflict is reported per item and stops the whole move.
/// </summary>
public sealed class DeploymentMoveService(
    AuditDbContext context,
    ILabelAccessService labelAccess,
    ILabelMutationCoordinator mutationCoordinator,
    ICurrentUserService currentUser,
    DeploymentMoveGraphAdjuster graphAdjuster) : IDeploymentMoveService
{
    private const int MaxItems = 200;

    public async Task<MoveDeploymentsResult> PreviewMoveAsync(
        MoveDeploymentsRequestDto? request,
        CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareAsync(request, cancellationToken);
        if (prepared.Status != MoveDeploymentsStatus.Success || prepared.Move is null)
            return new(prepared.Status);
        var items = await BuildItemsAsync(prepared.Move, cancellationToken);
        return new(MoveDeploymentsStatus.Success, items);
    }

    public async Task<MoveDeploymentsResult> MoveAsync(
        MoveDeploymentsRequestDto? request,
        CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareAsync(request, cancellationToken);
        if (prepared.Status != MoveDeploymentsStatus.Success || prepared.Move is null)
            return new(prepared.Status);
        var move = prepared.Move;

        var items = await BuildItemsAsync(move, cancellationToken);
        if (items.Items.Any(item => item.Conflict is not null))
            return new(MoveDeploymentsStatus.Conflict, items);

        var restarted = false;
        while (true)
        {
            var attempt = move;
            var serverIds = attempt.Snapshots.Select(item => item.CurrentServerId)
                .Append(attempt.TargetServerId).Distinct().ToArray();
            var checkedServers = serverIds.ToHashSet();
            var applicationIds = attempt.Snapshots.Select(item => item.ApplicationId).Distinct().ToArray();
            MoveDeploymentsResponseDto? conflictResponse = null;
            MoveDeploymentsResponseDto? successResponse = null;
            var innerStatus = MoveDeploymentsStatus.Success;
            var needsRestart = false;
            var changedServerAgain = false;

            try
            {
                var authorized = await mutationCoordinator.ExecuteAsync(
                    attempt.OwnerUserId,
                    serverIds,
                    applicationIds,
                    async token =>
                    {
                        var fresh = await ReloadAsync(attempt, token);
                        if (fresh is null)
                        {
                            innerStatus = MoveDeploymentsStatus.NotFound;
                            return;
                        }
                        if (fresh.Any(item => !checkedServers.Contains(item.CurrentServerId)))
                        {
                            // The deployment now listens on a server whose rights were not checked.
                            if (restarted)
                            {
                                changedServerAgain = true;
                                conflictResponse = await BuildItemsAsync(attempt with { Snapshots = fresh }, token);
                            }
                            else
                            {
                                needsRestart = true;
                            }
                            return;
                        }
                        var freshMove = attempt with { Snapshots = fresh };
                        var freshItems = await BuildItemsAsync(freshMove, token);
                        if (freshItems.Items.Any(item => item.Conflict is not null))
                        {
                            conflictResponse = freshItems;
                            return;
                        }

                        var movedIds = fresh.Select(item => item.PortMappingId).ToArray();
                        var mappings = await context.PortMappings
                            .Where(mapping => movedIds.Contains(mapping.Id))
                            .ToDictionaryAsync(mapping => mapping.Id, token);
                        if (mappings.Count != movedIds.Length)
                        {
                            innerStatus = MoveDeploymentsStatus.NotFound;
                            return;
                        }
                        foreach (var snapshot in fresh)
                        {
                            var mapping = mappings[snapshot.PortMappingId];
                            mapping.ServerId = attempt.TargetServerId;
                            mapping.PortNumber = snapshot.TargetPort;
                        }
                        await graphAdjuster.ApplyAsync(context, attempt.OwnerUserId, movedIds, attempt.TargetServerId, token);
                        await context.SaveChangesAsync(token);
                        successResponse = freshItems;
                    },
                    cancellationToken);
                if (!authorized)
                    return new(MoveDeploymentsStatus.Forbidden);
            }
            catch (DbUpdateException exception) when (IsUniqueViolation(exception))
            {
                // The unique index on the target port caught a move that raced another transaction.
                context.ChangeTracker.Clear();
                var retried = await PrepareAsync(request, cancellationToken);
                if (retried.Status != MoveDeploymentsStatus.Success || retried.Move is null)
                    return new(retried.Status);
                var currentItems = await BuildItemsAsync(retried.Move, cancellationToken);
                return new(MoveDeploymentsStatus.Conflict, currentItems);
            }

            if (innerStatus != MoveDeploymentsStatus.Success)
                return new(innerStatus);
            if (needsRestart)
            {
                // Start over once after the first transaction has ended, with an empty change tracker
                // so nothing of the first attempt can be saved by the second.
                restarted = true;
                context.ChangeTracker.Clear();
                var reprepared = await PrepareAsync(request, cancellationToken);
                if (reprepared.Status != MoveDeploymentsStatus.Success || reprepared.Move is null)
                    return new(reprepared.Status);
                move = reprepared.Move;
                var rechecked = await BuildItemsAsync(move, cancellationToken);
                if (rechecked.Items.Any(item => item.Conflict is not null))
                    return new(MoveDeploymentsStatus.Conflict, rechecked);
                continue;
            }
            if (changedServerAgain)
                return new(MoveDeploymentsStatus.Conflict, conflictResponse);
            return conflictResponse is not null
                ? new(MoveDeploymentsStatus.Conflict, conflictResponse)
                : new(MoveDeploymentsStatus.Success, successResponse);
        }
    }

    private async Task<SnapshotResult> PrepareAsync(MoveDeploymentsRequestDto? request, CancellationToken cancellationToken)
    {
        if (request is null || request.TargetServerId == Guid.Empty)
            return new(MoveDeploymentsStatus.InvalidRequest);
        if (request.Items is null || request.Items.Count is < 1 or > MaxItems)
            return new(MoveDeploymentsStatus.InvalidRequest);
        if (request.Items.Any(item => item is null || item.PortMappingId == Guid.Empty))
            return new(MoveDeploymentsStatus.InvalidRequest);
        if (request.Items.Any(item => item.PortNumber is < 1 or > 65535))
            return new(MoveDeploymentsStatus.InvalidRequest);
        if (request.Items.Select(item => item.PortMappingId).Distinct().Count() != request.Items.Count)
            return new(MoveDeploymentsStatus.InvalidRequest);

        var actorUserId = currentUser.UserId;
        if (string.IsNullOrWhiteSpace(actorUserId))
            return new(MoveDeploymentsStatus.Forbidden);

        var items = request.Items;
        var mappingIds = items.Select(item => item.PortMappingId).ToArray();
        var mappings = await context.PortMappings.AsNoTracking()
            .Where(mapping => mappingIds.Contains(mapping.Id))
            .ToDictionaryAsync(mapping => mapping.Id, cancellationToken);
        if (mappings.Count != mappingIds.Length)
            return new(MoveDeploymentsStatus.NotFound);

        var applicationIds = mappings.Values.Select(mapping => mapping.AppId).Distinct().ToArray();
        var applications = await context.Applications.AsNoTracking()
            .Where(application => applicationIds.Contains(application.Id))
            .Select(application => new { application.Id, application.AppName, application.OwnerUserId })
            .ToDictionaryAsync(application => application.Id, cancellationToken);
        var serverIds = mappings.Values.Select(mapping => mapping.ServerId).ToArray();
        var serverNames = await context.Servers.AsNoTracking()
            .Where(server => serverIds.Contains(server.Id) || server.Id == request.TargetServerId)
            .Select(server => new { server.Id, server.Hostname })
            .ToDictionaryAsync(server => server.Id, server => server.Hostname, cancellationToken);

        var applicationAccess = new Dictionary<Guid, ResourceLabelAccessDto?>();
        var serverAccess = new Dictionary<Guid, ResourceLabelAccessDto?>();
        string? ownerUserId = null;
        var snapshots = new List<MappingSnapshot>();

        foreach (var item in items)
        {
            var mapping = mappings[item.PortMappingId];
            if (!applications.ContainsKey(mapping.AppId) || !serverNames.ContainsKey(mapping.ServerId))
                return new(MoveDeploymentsStatus.NotFound);
            if (!applicationAccess.TryGetValue(mapping.AppId, out var appAccess))
                applicationAccess[mapping.AppId] = appAccess = await labelAccess.GetApplicationAccessAsync(mapping.AppId, cancellationToken);
            if (appAccess is null)
                return new(MoveDeploymentsStatus.NotFound);
            if (!appAccess.Capabilities.CanEditProperties)
                return new(MoveDeploymentsStatus.Forbidden);

            if (!serverAccess.TryGetValue(mapping.ServerId, out var sourceAccess))
                serverAccess[mapping.ServerId] = sourceAccess = await labelAccess.GetServerAccessAsync(mapping.ServerId, cancellationToken);
            if (sourceAccess is null || !sourceAccess.Capabilities.CanEditProperties ||
                sourceAccess.OwnerUserId != appAccess.OwnerUserId)
                return new(MoveDeploymentsStatus.Forbidden);

            if (!serverAccess.TryGetValue(request.TargetServerId, out var targetAccess))
                serverAccess[request.TargetServerId] = targetAccess = await labelAccess.GetServerAccessAsync(request.TargetServerId, cancellationToken);
            if (targetAccess is null || !targetAccess.Capabilities.CanEditProperties ||
                targetAccess.OwnerUserId != appAccess.OwnerUserId)
                return new(MoveDeploymentsStatus.Forbidden);

            if (ownerUserId is null)
                ownerUserId = appAccess.OwnerUserId;
            else if (ownerUserId != appAccess.OwnerUserId)
                return new(MoveDeploymentsStatus.Forbidden);

            var application = applications[mapping.AppId];
            if (mapping.OwnerUserId != appAccess.OwnerUserId || application.OwnerUserId != appAccess.OwnerUserId)
                return new(MoveDeploymentsStatus.Forbidden);

            snapshots.Add(new MappingSnapshot(
                mapping.Id,
                mapping.AppId,
                application.AppName,
                mapping.ServerId,
                serverNames[mapping.ServerId],
                mapping.PortNumber,
                item.PortNumber ?? mapping.PortNumber,
                item.PortNumber));
        }

        return new(
            MoveDeploymentsStatus.Success,
            new PreparedMove(
                ownerUserId!,
                actorUserId!,
                request.TargetServerId,
                request.Items,
                snapshots));
    }

    private async Task<IReadOnlyList<MappingSnapshot>?> ReloadAsync(PreparedMove move, CancellationToken cancellationToken)
    {
        var ids = move.Snapshots.Select(snapshot => snapshot.PortMappingId).ToArray();
        var mappings = await context.PortMappings.AsNoTracking()
            .Where(mapping => ids.Contains(mapping.Id))
            .ToDictionaryAsync(mapping => mapping.Id, cancellationToken);
        if (mappings.Count != ids.Length) return null;

        var serverIds = move.Snapshots.Select(snapshot => snapshot.CurrentServerId)
            .Concat(mappings.Values.Select(mapping => mapping.ServerId))
            .Append(move.TargetServerId)
            .Distinct().ToArray();
        var serverNames = await context.Servers.AsNoTracking()
            .Where(server => serverIds.Contains(server.Id))
            .Select(server => new { server.Id, server.Hostname })
            .ToDictionaryAsync(server => server.Id, server => server.Hostname, cancellationToken);
        var reloaded = new List<MappingSnapshot>();
        foreach (var snapshot in move.Snapshots)
        {
            var mapping = mappings[snapshot.PortMappingId];
            var currentHostname = snapshot.CurrentServerId == mapping.ServerId
                ? snapshot.CurrentServerHostname
                : serverNames.GetValueOrDefault(mapping.ServerId, string.Empty);
            reloaded.Add(snapshot with
            {
                CurrentServerId = mapping.ServerId,
                CurrentServerHostname = currentHostname,
                CurrentPort = mapping.PortNumber,
                TargetPort = snapshot.RequestedPort ?? mapping.PortNumber
            });
        }
        return reloaded;
    }

    private async Task<MoveDeploymentsResponseDto> BuildItemsAsync(PreparedMove move, CancellationToken cancellationToken)
    {
        var targetPorts = move.Snapshots.Select(snapshot => snapshot.TargetPort).Distinct().ToArray();
        var holders = await context.PortMappings.AsNoTracking()
            .Where(mapping => mapping.OwnerUserId == move.OwnerUserId &&
                              mapping.ServerId == move.TargetServerId &&
                              targetPorts.Contains(mapping.PortNumber))
            .Select(mapping => new { mapping.Id, mapping.PortNumber, mapping.AppId })
            .ToListAsync(cancellationToken);
        var holderApplicationIds = holders.Select(holder => holder.AppId).Distinct().ToArray();
        var holderNames = holderApplicationIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await context.Applications.AsNoTracking()
                .Where(application => holderApplicationIds.Contains(application.Id))
                .ToDictionaryAsync(application => application.Id, application => application.AppName, cancellationToken);
        var portCounts = move.Snapshots
            .GroupBy(snapshot => snapshot.TargetPort)
            .ToDictionary(group => group.Key, group => group.Count());
        var readableCache = new Dictionary<Guid, bool>();
        var responses = new List<MoveDeploymentItemResponseDto>();

        foreach (var snapshot in move.Snapshots)
        {
            string? conflict = null;
            string? conflictApplicationName = null;
            if (snapshot.CurrentServerId == move.TargetServerId)
            {
                conflict = MoveConflictKinds.AlreadyOnTarget;
            }
            else if (portCounts[snapshot.TargetPort] > 1)
            {
                conflict = MoveConflictKinds.DuplicateInRequest;
            }
            else
            {
                var holder = holders.FirstOrDefault(candidate =>
                    candidate.PortNumber == snapshot.TargetPort &&
                    candidate.Id != snapshot.PortMappingId);
                if (holder is not null)
                {
                    conflict = MoveConflictKinds.PortInUse;
                    if (!readableCache.TryGetValue(holder.AppId, out var readable))
                        readableCache[holder.AppId] = readable =
                            await labelAccess.GetApplicationAccessAsync(move.ActorUserId, holder.AppId, cancellationToken) is not null;
                    if (readable && holderNames.TryGetValue(holder.AppId, out var holderName))
                        conflictApplicationName = holderName;
                }
            }

            responses.Add(new MoveDeploymentItemResponseDto
            {
                PortMappingId = snapshot.PortMappingId,
                ApplicationId = snapshot.ApplicationId,
                ApplicationName = snapshot.ApplicationName,
                CurrentServerId = snapshot.CurrentServerId,
                CurrentServerHostname = snapshot.CurrentServerHostname,
                CurrentPort = snapshot.CurrentPort,
                TargetPort = snapshot.TargetPort,
                Conflict = conflict,
                ConflictApplicationName = conflictApplicationName
            });
        }
        return new MoveDeploymentsResponseDto { Items = responses };
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private sealed record PreparedMove(
        string OwnerUserId,
        string ActorUserId,
        Guid TargetServerId,
        IReadOnlyList<MoveDeploymentItemDto> Items,
        IReadOnlyList<MappingSnapshot> Snapshots);

    private sealed record MappingSnapshot(
        Guid PortMappingId,
        Guid ApplicationId,
        string ApplicationName,
        Guid CurrentServerId,
        string CurrentServerHostname,
        int CurrentPort,
        int TargetPort,
        int? RequestedPort);

    private sealed record SnapshotResult(MoveDeploymentsStatus Status, PreparedMove? Move = null);
}
