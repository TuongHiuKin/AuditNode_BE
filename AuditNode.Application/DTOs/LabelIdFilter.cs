using AuditNode.Application.Exceptions;

namespace AuditNode.Application.DTOs;

/// <summary>
/// The labelIds query parameter: label ids from GET /api/v1/labels, repeated once per id. A row
/// matches when it carries at least one of them. The limit counts the ids as sent, before
/// repeated ones are removed.
/// </summary>
public static class LabelIdFilter
{
    public const int MaxIds = 20;

    /// <summary>
    /// Validates the ids and returns each one once in a stable order, so the cursor fingerprint
    /// does not depend on the order or the repetition of the query values. Returns null when no
    /// label id was sent.
    /// </summary>
    public static Guid[]? Normalize(IReadOnlyCollection<Guid>? labelIds)
    {
        if (labelIds is null || labelIds.Count == 0) return null;
        if (labelIds.Count > MaxIds)
            throw new CatalogQueryValidationException($"At most {MaxIds} labelIds values may be supplied.");
        if (labelIds.Any(id => id == Guid.Empty))
            throw new CatalogQueryValidationException("A labelIds value must be a non-empty label id.");
        return labelIds.Distinct().OrderBy(id => id).ToArray();
    }
}
