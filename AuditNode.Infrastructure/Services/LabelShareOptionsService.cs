using AuditNode.Application.DTOs;
using AuditNode.Application.Interfaces;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AuditNode.Infrastructure.Services;

/// <summary>
/// Candidate users for sharing a label with.
///
/// Two rules keep this from being a directory search:
///
/// 1. The caller supplies a complete username or email address, not a fragment. The endpoint is
///    reachable by anyone who owns a label, so prefix matching would let them page through every
///    account in the system by typing one letter at a time.
/// 2. The email address is never returned. It is an accepted way to identify the person to share
///    with, not something to read back — otherwise typing an address confirms which accounts
///    exist, and hands over an address the caller did not already know.
///
/// The admin console keeps its fuzzy search; that surface is restricted to SystemAdmin.
/// </summary>
public sealed class LabelShareOptionsService(
    AuditDbContext context,
    IIdentityAdminService identities,
    ICurrentUserService currentUser) : ILabelShareOptionsService
{
    /// <summary>
    /// How many candidates the directory scan may consider. Exact matching means at most a handful
    /// can match, so this is an upper bound on work, not a page size.
    /// </summary>
    private const int DirectoryCandidateLimit = 100;

    public async Task<LabelShareOptionsDto?> GetAsync(
        Guid labelId,
        string search,
        int first,
        int max,
        CancellationToken cancellationToken = default)
    {
        var actorUserId = currentUser.UserId;
        if (string.IsNullOrWhiteSpace(actorUserId)) return null;

        var labelKind = await context.Labels.IgnoreQueryFilters().AsNoTracking()
            .Where(label => label.Id == labelId &&
                            label.OwnerUserId != null &&
                            label.OwnerUserId == actorUserId)
            .Select(label => label.Kind)
            .SingleOrDefaultAsync(cancellationToken);
        if (labelKind is null) return null;

        var sharesAllOwnerResources = labelKind == LabelKinds.Owner;
        var warningCode = sharesAllOwnerResources
            ? LabelShareWarningCodes.OwnerLabelSharesAllOwnerResources
            : null;
        var normalizedSearch = search.Trim();
        if (normalizedSearch.Length is < 3 or > 100)
            return new LabelShareOptionsDto([], sharesAllOwnerResources, warningCode);

        var users = (await identities.ListUsersAsync(
                normalizedSearch,
                0,
                DirectoryCandidateLimit,
                cancellationToken))
            .Where(user => user.Enabled &&
                           !string.Equals(user.Id, actorUserId, StringComparison.Ordinal))
            // Exact only, case-insensitive: a username or a full email address, nothing else.
            .Where(user => IsExactMatch(user, normalizedSearch))
            .OrderBy(user => user.Username, StringComparer.OrdinalIgnoreCase)
            .Skip(Math.Clamp(first, 0, DirectoryCandidateLimit))
            .Take(Math.Clamp(max, 1, 20))
            // Email is deliberately absent from the projection.
            .Select(user => new LabelShareOptionUserDto(user.Id, user.Username))
            .ToList();

        return new LabelShareOptionsDto(users, sharesAllOwnerResources, warningCode);
    }

    private static bool IsExactMatch(IdentityAdminUserDto user, string search) =>
        string.Equals(user.Username, search, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(user.Email, search, StringComparison.OrdinalIgnoreCase);
}
