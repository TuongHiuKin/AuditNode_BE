using System.Net;

namespace AuditNode.Infrastructure.Runtime;

/// <summary>
/// Settings for the phase 3 runtime prober, bound from the <c>RuntimeProbe</c> configuration
/// section. Every value has a code default so the section can stay empty; an empty
/// <see cref="AllowedRanges"/> means probing is disabled, not that every address is allowed.
/// </summary>
public sealed class RuntimeProbeOptions
{
    public const string SectionName = "RuntimeProbe";

    /// <summary>
    /// Addresses or CIDR networks the prober may contact. Empty disables probing entirely.
    /// </summary>
    public string[] AllowedRanges { get; set; } = [];

    /// <summary>
    /// Whether this instance runs the prober. Every instance serves REST and the hub, but only
    /// one may contact the targets: two probing instances check each port mapping twice per
    /// interval. Defaults to true, so a single-instance deployment needs no setting.
    /// </summary>
    public bool RunProber { get; set; } = true;

    /// <summary>Seconds between two probe rounds for the same target.</summary>
    public int IntervalSeconds { get; set; } = 30;

    /// <summary>Seconds a single TCP connect or HTTP request may take.</summary>
    public int TimeoutSeconds { get; set; } = 3;

    /// <summary>How many targets one round may check at the same time.</summary>
    public int MaxParallel { get; set; } = 20;

    /// <summary>How long status changes are kept before the prober prunes them.</summary>
    public int HistoryHours { get; set; } = 24;

    /// <summary>
    /// Returns one message per invalid setting, or an empty list when the configuration can be
    /// used. Called at startup so a typo stops the API instead of a prober that silently
    /// contacts nothing.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        foreach (var entry in AllowedRanges ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                errors.Add($"{SectionName}:AllowedRanges contains an empty entry.");
            }
            else if (entry.Contains('/', StringComparison.Ordinal))
            {
                if (!IPNetwork.TryParse(entry, out _))
                    errors.Add($"{SectionName}:AllowedRanges entry '{entry}' is not a valid CIDR range.");
            }
            else if (!IPAddress.TryParse(entry, out _))
            {
                errors.Add($"{SectionName}:AllowedRanges entry '{entry}' is not a valid IP address or CIDR range.");
            }
        }

        if (IntervalSeconds <= 0)
            errors.Add($"{SectionName}:IntervalSeconds must be greater than zero.");
        if (TimeoutSeconds <= 0)
            errors.Add($"{SectionName}:TimeoutSeconds must be greater than zero.");
        if (MaxParallel <= 0)
            errors.Add($"{SectionName}:MaxParallel must be greater than zero.");
        if (HistoryHours <= 0)
            errors.Add($"{SectionName}:HistoryHours must be greater than zero.");

        return errors;
    }
}
