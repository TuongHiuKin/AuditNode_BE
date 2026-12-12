namespace AuditNode.Infrastructure.Runtime;

/// <summary>
/// What one check saw: the status to store and, when the port answered, how long the check took.
/// </summary>
public sealed record ProbeOutcome(string Status, int? LatencyMs);
