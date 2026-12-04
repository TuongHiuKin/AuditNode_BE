namespace AuditNode.Application.DTOs;

public static class LabelShareWarningCodes
{
    public const string OwnerLabelSharesAllOwnerResources = "owner_label_shares_all_owner_resources";
}

/// <summary>
/// A candidate to share a label with. The email address is intentionally absent: it is accepted as
/// input to identify the person, but echoing it back would confirm which accounts exist and hand
/// the caller an address they did not already know.
/// </summary>
public sealed record LabelShareOptionUserDto(
    string Id,
    string Username);

public sealed record LabelShareOptionsDto(
    IReadOnlyList<LabelShareOptionUserDto> Users,
    bool SharesAllOwnerResources,
    string? WarningCode);
