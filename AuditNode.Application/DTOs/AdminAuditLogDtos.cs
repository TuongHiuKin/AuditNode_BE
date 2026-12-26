namespace AuditNode.Application.DTOs;

/// <summary>
/// One entry of the administrative audit log as the console reads it. <see cref="Details"/> is
/// null for an action that carries no details.
/// </summary>
public sealed record AdminAuditLogEntryDto(
    Guid Id,
    DateTime At,
    string ActorUserId,
    string ActorUsername,
    string Action,
    string TargetUserId,
    string TargetUsername,
    IReadOnlyDictionary<string, string>? Details);
