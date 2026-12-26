namespace AuditNode.Domain.Entities;

/// <summary>
/// One recorded administrative change. The two user names are copies taken when the change was
/// made, so an entry stays readable after an account is renamed or deleted; there is no foreign
/// key to the identity table.
/// </summary>
public class AdminAuditEntry
{
    public Guid Id { get; set; }

    /// <summary>When the change was made, in UTC.</summary>
    public DateTime At { get; set; }

    public string ActorUserId { get; set; } = string.Empty;

    /// <summary>The actor's name as the identity store held it at the time of the change.</summary>
    public string ActorUsername { get; set; } = string.Empty;

    /// <summary>One of <see cref="Constants.AdminAuditActions"/>.</summary>
    public string Action { get; set; } = string.Empty;

    public string TargetUserId { get; set; } = string.Empty;

    /// <summary>The target's name as the identity store held it at the time of the change.</summary>
    public string TargetUsername { get; set; } = string.Empty;

    /// <summary>Flat text-to-text facts about the change, or null when the action carries none.</summary>
    public Dictionary<string, string>? Details { get; set; }
}
