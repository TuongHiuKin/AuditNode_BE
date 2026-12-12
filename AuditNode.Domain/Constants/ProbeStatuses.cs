namespace AuditNode.Domain.Constants;

/// <summary>
/// Result of the latest probe for one port mapping. "Unknown" covers a port that has never
/// been checked and a check that produced no answer this round.
/// </summary>
public static class ProbeStatuses
{
    public const string Unknown = "UNKNOWN";
    public const string Up = "UP";
    public const string Down = "DOWN";

    public static readonly IReadOnlyList<string> All = [Unknown, Up, Down];
}
