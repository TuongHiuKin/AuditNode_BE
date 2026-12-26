using System.Data;
using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace AuditNode.Infrastructure.Services;

public sealed class LabelGrantService(
    AuditDbContext context,
    ICurrentUserService currentUser,
    IIdentityAdminService identities,
    TimeProvider timeProvider,
    ILogger<LabelGrantService> logger) : ILabelGrantService
{
    public async Task<IReadOnlyList<LabelGrantDto>?> ListAsync(
        Guid labelId,
        string? actingOwnerUserId = null,
        CancellationToken cancellationToken = default)
    {
        var ownerUserId = await ResolveActingOwnerAsync(actingOwnerUserId, cancellationToken);
        if (ownerUserId is null) return null;
        var labelKind = await context.Labels.IgnoreQueryFilters().AsNoTracking()
            .Where(label => label.Id == labelId &&
                            label.OwnerUserId != null &&
                            label.OwnerUserId == ownerUserId)
            .Select(label => label.Kind)
            .SingleOrDefaultAsync(cancellationToken);
        if (labelKind is null) return null;

        var grants = await context.LabelGrants.IgnoreQueryFilters().AsNoTracking()
            .Where(grant => grant.LabelId == labelId && grant.GranteeUserId != null)
            .OrderBy(grant => grant.CreatedAt)
            .ToListAsync(cancellationToken);
        return grants.Select(grant => ToDto(grant, labelKind)).ToList();
    }

    public async Task<LabelGrantMutationResult> CreateAsync(
        Guid labelId,
        CreateLabelGrantDto request,
        string? actingOwnerUserId = null,
        CancellationToken cancellationToken = default)
    {
        var actorUserId = currentUser.UserId;
        if (string.IsNullOrWhiteSpace(actorUserId)) return Denied();
        var ownerUserId = await ResolveActingOwnerAsync(actingOwnerUserId, cancellationToken);
        if (ownerUserId is null) return Denied();
        if (!ValidPermission(request.Permission) ||
            string.IsNullOrWhiteSpace(request.GranteeUserId) ||
            !ValidExpiry(request.ExpiresAt))
            return Invalid();

        // Authenticate the catalog owner before consulting the identity directory so callers
        // cannot use this service to probe whether an arbitrary account exists or is enabled.
        if (!await IsOwnerAsync(labelId, ownerUserId, cancellationToken)) return Denied();

        var identity = await identities.GetUserAsync(request.GranteeUserId, cancellationToken);
        if (identity is null || !identity.Enabled) return Invalid();

        await using var transaction = await BeginMutationAsync(cancellationToken);
        var label = await LockLabelAsync(labelId, cancellationToken);
        if (!OwnedBy(label, ownerUserId) || request.GranteeUserId == ownerUserId) return Denied();

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var existing = await LockUnrevokedUserGrantAsync(labelId, request.GranteeUserId, cancellationToken);
        Guid? replacedExpiredGrantId = null;
        if (existing is not null)
        {
            if (!ConsistentUnrevokedUserGrant(label!, existing)) return Denied();
            if (existing.ExpiresAt is null || existing.ExpiresAt > now) return Conflict();

            // The partial unique index covers every unrevoked user grant, including an expired
            // one. Revoke and flush the historical row first, while retaining the label lock and
            // transaction, so the replacement insert remains atomic and index-safe.
            context.Entry(existing).Property(item => item.Version).OriginalValue = existing.Version;
            existing.RevokedAt = now;
            existing.UpdatedAt = now;
            existing.Version++;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                return Conflict();
            }
            replacedExpiredGrantId = existing.Id;
        }

        var grant = new LabelGrant
        {
            Id = Guid.NewGuid(),
            OwnerUserId = label!.OwnerUserId!,
            LabelId = label.Id,
            GranteeUserId = request.GranteeUserId,
            Permission = request.Permission,
            ExpiresAt = request.ExpiresAt?.UtcDateTime,
            Version = 1,
            CreatedByUserId = actorUserId,
            CreatedAt = now,
            UpdatedAt = now
        };
        context.LabelGrants.Add(grant);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return Conflict();
        }

        // The grant and its audit entry share the transaction: the entry is saved here, before
        // the commit, so a failed entry write leaves the grant uncommitted.
        if (Recording(actorUserId, ownerUserId))
        {
            await AddGrantAuditEntryAsync(
                AdminAuditActions.GrantCreated,
                actorUserId,
                ownerUserId,
                LabelText(label!),
                grant.GranteeUserId!,
                request.Permission,
                cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
        }

        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        logger.LogInformation(
            "Label user grant created. LabelId={LabelId} GrantId={GrantId} ReplacedExpiredGrantId={ReplacedExpiredGrantId} ActorUserId={ActorUserId} GranteeUserId={GranteeUserId} Permission={Permission}",
            labelId, grant.Id, replacedExpiredGrantId, actorUserId, request.GranteeUserId, request.Permission);
        return Success(grant, label.Kind);
    }

    public async Task<LabelGrantMutationResult> UpdateAsync(
        Guid labelId,
        Guid grantId,
        UpdateLabelGrantDto request,
        string? actingOwnerUserId = null,
        CancellationToken cancellationToken = default)
    {
        var actorUserId = currentUser.UserId;
        if (string.IsNullOrWhiteSpace(actorUserId)) return Denied();
        var ownerUserId = await ResolveActingOwnerAsync(actingOwnerUserId, cancellationToken);
        if (ownerUserId is null) return Denied();
        if (!ValidPermission(request.Permission) || request.Version < 1 || !ValidExpiry(request.ExpiresAt))
            return Invalid();

        if (!await IsOwnerAsync(labelId, ownerUserId, cancellationToken)) return Denied();
        var granteeUserId = await context.LabelGrants.IgnoreQueryFilters().AsNoTracking()
            .Where(grant => grant.Id == grantId &&
                            grant.LabelId == labelId &&
                            grant.OwnerUserId == ownerUserId &&
                            grant.GranteeUserId != null &&
                            grant.TokenHash == null &&
                            grant.RevokedAt == null)
            .Select(grant => grant.GranteeUserId)
            .SingleOrDefaultAsync(cancellationToken);
        if (granteeUserId is null) return Denied();

        // The identity store cannot participate in this PostgreSQL transaction. Validate first, then lock
        // and re-check every database invariant before applying the mutation.
        var identity = await identities.GetUserAsync(granteeUserId, cancellationToken);
        if (identity is null || !identity.Enabled) return Invalid();

        await using var transaction = await BeginMutationAsync(cancellationToken);
        var label = await LockLabelAsync(labelId, cancellationToken);
        if (!OwnedBy(label, ownerUserId)) return Denied();

        var grant = await LockGrantAsync(labelId, grantId, cancellationToken);
        if (!ConsistentUnrevokedUserGrant(label!, grant)) return Denied();
        if (grant!.Version != request.Version) return Conflict();
        if (!string.Equals(grant.GranteeUserId, granteeUserId, StringComparison.Ordinal)) return Denied();

        context.Entry(grant).Property(item => item.Version).OriginalValue = request.Version;
        grant.Permission = request.Permission;
        grant.ExpiresAt = request.ExpiresAt?.UtcDateTime;
        grant.Version++;
        grant.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;

        Func<Task>? audit = Recording(actorUserId, ownerUserId)
            ? () => AddGrantAuditEntryAsync(
                AdminAuditActions.GrantUpdated,
                actorUserId,
                ownerUserId,
                LabelText(label!),
                grant.GranteeUserId!,
                request.Permission,
                cancellationToken)
            : null;
        if (!await SaveMutationAsync(transaction, cancellationToken, audit)) return Conflict();
        logger.LogInformation(
            "Label user grant updated. LabelId={LabelId} GrantId={GrantId} ActorUserId={ActorUserId} Permission={Permission}",
            labelId, grant.Id, actorUserId, grant.Permission);
        return Success(grant, label!.Kind);
    }

    public async Task<LabelGrantMutationResult> RevokeAsync(
        Guid labelId,
        Guid grantId,
        long version,
        string? actingOwnerUserId = null,
        CancellationToken cancellationToken = default)
    {
        var actorUserId = currentUser.UserId;
        if (string.IsNullOrWhiteSpace(actorUserId) || version < 1) return Denied();
        var ownerUserId = await ResolveActingOwnerAsync(actingOwnerUserId, cancellationToken);
        if (ownerUserId is null) return Denied();

        await using var transaction = await BeginMutationAsync(cancellationToken);
        var label = await LockLabelAsync(labelId, cancellationToken);
        if (!OwnedBy(label, ownerUserId)) return Denied();

        var grant = await LockGrantAsync(labelId, grantId, cancellationToken);
        if (!ConsistentUnrevokedUserGrant(label!, grant)) return Denied();
        if (grant!.Version != version) return Conflict();

        context.Entry(grant).Property(item => item.Version).OriginalValue = version;
        grant.RevokedAt = timeProvider.GetUtcNow().UtcDateTime;
        grant.UpdatedAt = grant.RevokedAt.Value;
        grant.Version++;

        Func<Task>? audit = Recording(actorUserId, ownerUserId)
            ? () => AddGrantAuditEntryAsync(
                AdminAuditActions.GrantRevoked,
                actorUserId,
                ownerUserId,
                LabelText(label!),
                grant.GranteeUserId!,
                grant.Permission,
                cancellationToken)
            : null;
        if (!await SaveMutationAsync(transaction, cancellationToken, audit)) return Conflict();
        logger.LogInformation(
            "Label user grant revoked. LabelId={LabelId} GrantId={GrantId} ActorUserId={ActorUserId}",
            labelId, grant.Id, actorUserId);
        return Success(grant, label!.Kind);
    }

    private bool ValidExpiry(DateTimeOffset? expiresAt) =>
        expiresAt is null || expiresAt > timeProvider.GetUtcNow();

    /// <summary>
    /// Resolves whose catalog the caller is acting on.
    ///
    /// Without <paramref name="actingOwnerUserId"/> the actor is the owner, which is the
    /// normal path. When it is supplied it must differ from the actor and the actor must
    /// hold SystemAdmin: only then may an administrator manage another user's sharing.
    /// </summary>
    private async Task<string?> ResolveActingOwnerAsync(
        string? actingOwnerUserId,
        CancellationToken cancellationToken)
    {
        var actorUserId = currentUser.UserId;
        if (string.IsNullOrWhiteSpace(actorUserId)) return null;
        if (string.IsNullOrWhiteSpace(actingOwnerUserId)) return actorUserId;

        var target = actingOwnerUserId.Trim();
        if (string.Equals(target, actorUserId, StringComparison.Ordinal)) return actorUserId;

        var actor = await identities.GetUserAsync(actorUserId, cancellationToken);
        if (actor is null || !actor.Enabled || !actor.IsSystemAdmin) return null;
        return target;
    }

    private static bool ValidPermission(string permission) =>
        permission is LabelGrantPermissions.Viewer or LabelGrantPermissions.Editor;

    private static bool OwnedBy(Label? label, string actorUserId) =>
        label?.OwnerUserId is not null &&
        string.Equals(label.OwnerUserId, actorUserId, StringComparison.Ordinal);

    private static bool ConsistentUnrevokedUserGrant(Label label, LabelGrant? grant) =>
        grant is not null &&
        grant.GranteeUserId is not null &&
        grant.TokenHash is null &&
        grant.RevokedAt is null &&
        string.Equals(grant.OwnerUserId, label.OwnerUserId, StringComparison.Ordinal);

    private Task<bool> IsOwnerAsync(Guid labelId, string? userId, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(userId)
            ? Task.FromResult(false)
            : context.Labels.IgnoreQueryFilters().AsNoTracking().AnyAsync(
                label => label.Id == labelId &&
                         label.OwnerUserId != null &&
                         label.OwnerUserId == userId,
                cancellationToken);

    private async Task<bool> SaveMutationAsync(
        IDbContextTransaction? transaction,
        CancellationToken cancellationToken,
        Func<Task>? recordAudit = null)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return false;
        }

        // The audit entry is written only once the change itself was accepted, and a failed write
        // throws before the commit: the change and its entry are stored together or not at all.
        if (recordAudit is not null)
        {
            await recordAudit();
            await context.SaveChangesAsync(cancellationToken);
        }

        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Only a change an administrator makes in another user's catalog is recorded; an owner
    /// managing the own sharing is not.
    /// </summary>
    private static bool Recording(string actorUserId, string ownerUserId) =>
        !string.Equals(actorUserId, ownerUserId, StringComparison.Ordinal);

    private static string LabelText(Label label) => $"{label.Key}:{label.Value}";

    /// <summary>
    /// Builds the audit entry for a grant change and adds it to the open context. The two names
    /// come from the identity store; the target is the owner of the catalog the grant belongs to.
    /// </summary>
    private async Task AddGrantAuditEntryAsync(
        string action,
        string actorUserId,
        string ownerUserId,
        string labelText,
        string granteeUserId,
        string permission,
        CancellationToken cancellationToken)
    {
        var actor = await identities.GetUserAsync(actorUserId, cancellationToken);
        var owner = await identities.GetUserAsync(ownerUserId, cancellationToken);
        var grantee = await identities.GetUserAsync(granteeUserId, cancellationToken);

        AdminAuditWriter.Add(
            context,
            timeProvider.GetUtcNow().UtcDateTime,
            action,
            actorUserId,
            actor?.Username ?? actorUserId,
            ownerUserId,
            owner?.Username ?? ownerUserId,
            new Dictionary<string, string>
            {
                ["label"] = labelText,
                ["grantee"] = grantee?.Username ?? granteeUserId,
                ["permission"] = permission,
            });
    }

    private async Task<IDbContextTransaction?> BeginMutationAsync(CancellationToken cancellationToken) =>
        context.Database.IsRelational()
            ? await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;

    private async Task<Label?> LockLabelAsync(Guid labelId, CancellationToken cancellationToken) =>
        context.Database.IsRelational()
            ? await context.Labels
                .FromSqlInterpolated($"SELECT * FROM labels WHERE id = {labelId} FOR UPDATE")
                .IgnoreQueryFilters()
                .SingleOrDefaultAsync(cancellationToken)
            : await context.Labels.IgnoreQueryFilters()
                .SingleOrDefaultAsync(label => label.Id == labelId, cancellationToken);

    private async Task<LabelGrant?> LockGrantAsync(
        Guid labelId,
        Guid grantId,
        CancellationToken cancellationToken) =>
        context.Database.IsRelational()
            ? await context.LabelGrants
                .FromSqlInterpolated($"SELECT * FROM label_grants WHERE label_id = {labelId} AND id = {grantId} FOR UPDATE")
                .IgnoreQueryFilters()
                .SingleOrDefaultAsync(cancellationToken)
            : await context.LabelGrants.IgnoreQueryFilters().SingleOrDefaultAsync(
                grant => grant.LabelId == labelId && grant.Id == grantId,
                cancellationToken);

    private async Task<LabelGrant?> LockUnrevokedUserGrantAsync(
        Guid labelId,
        string granteeUserId,
        CancellationToken cancellationToken) =>
        context.Database.IsRelational()
            ? await context.LabelGrants
                .FromSqlInterpolated($"SELECT * FROM label_grants WHERE label_id = {labelId} AND grantee_user_id = {granteeUserId} AND revoked_at IS NULL FOR UPDATE")
                .IgnoreQueryFilters()
                .SingleOrDefaultAsync(cancellationToken)
            : await context.LabelGrants.IgnoreQueryFilters().SingleOrDefaultAsync(
                grant => grant.LabelId == labelId &&
                         grant.GranteeUserId == granteeUserId &&
                         grant.RevokedAt == null,
                cancellationToken);

    private static LabelGrantDto ToDto(LabelGrant grant, string labelKind)
    {
        var sharesAllOwnerResources = labelKind == LabelKinds.Owner;
        return new(
        grant.Id,
        grant.LabelId,
        grant.GranteeUserId!,
        grant.Permission,
        ToOffset(grant.ExpiresAt),
        ToOffset(grant.RevokedAt),
        grant.Version,
        sharesAllOwnerResources,
        sharesAllOwnerResources ? LabelShareWarningCodes.OwnerLabelSharesAllOwnerResources : null);
    }

    private static DateTimeOffset? ToOffset(DateTime? value) =>
        value.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc))
            : null;

    private static LabelGrantMutationResult Success(LabelGrant grant, string labelKind) =>
        new(LabelGrantMutationStatus.Success, ToDto(grant, labelKind));

    private static LabelGrantMutationResult Denied() => new(LabelGrantMutationStatus.Denied);
    private static LabelGrantMutationResult Invalid() => new(LabelGrantMutationStatus.Invalid);
    private static LabelGrantMutationResult Conflict() => new(LabelGrantMutationStatus.Conflict);
}
