using System.Collections.Concurrent;
using AuditNode.Domain.Constants;
using AuditNode.Domain.Entities;
using AuditNode.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuditNode.Infrastructure.Runtime;

/// <summary>
/// One pass over the enabled port mappings: contact only targets the allowed ranges permit, keep
/// the latest status per port, record the transitions, and drop history outside the retention
/// window. A candidate is checked against the allow-list immediately before it is contacted.
/// </summary>
public sealed class RuntimeProbeRound(
    AuditDbContext context,
    PortProber prober,
    ProbeAddressAllowList allowList,
    IOptions<RuntimeProbeOptions> options,
    TimeProvider timeProvider)
{
    /// <summary>Returns how many targets were checked.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!allowList.IsEnabled) return 0;

        var candidates = await LoadCandidatesAsync(cancellationToken);
        if (candidates.Count == 0) return 0;

        var outcomes = new ConcurrentBag<(Guid PortMappingId, ProbeOutcome Outcome)>();
        var settings = options.Value;
        var timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
        var parallelism = new ParallelOptions
        {
            MaxDegreeOfParallelism = settings.MaxParallel,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(candidates, parallelism, async (candidate, token) =>
        {
            var outcome = await prober.ProbeAsync(candidate.Target, timeout, token);
            outcomes.Add((candidate.PortMappingId, outcome));
        });

        var now = timeProvider.GetUtcNow().UtcDateTime;
        await StoreAsync(outcomes, now, cancellationToken);
        await PruneAsync(now, cancellationToken);

        return outcomes.Count;
    }

    private async Task<List<Candidate>> LoadCandidatesAsync(CancellationToken cancellationToken)
    {
        var rows = await context.PortMappings
            .AsNoTracking()
            .Where(mapping => mapping.ProbeEnabled && mapping.Server != null)
            .Select(mapping => new
            {
                mapping.Id,
                Host = mapping.Server!.IpAddress,
                mapping.PortNumber,
                mapping.ProbeKind,
                mapping.ProbeHttpPath
            })
            .ToListAsync(cancellationToken);

        return rows
            .Where(row => row.PortNumber > 0 && !string.IsNullOrWhiteSpace(row.Host))
            .Where(row => allowList.IsAllowed(row.Host))
            .Select(row => new Candidate(
                row.Id,
                new ProbeTarget(row.Host, row.PortNumber, row.ProbeKind, row.ProbeHttpPath)))
            .ToList();
    }

    private async Task StoreAsync(
        IEnumerable<(Guid PortMappingId, ProbeOutcome Outcome)> outcomes,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var collected = outcomes.ToList();
        if (collected.Count == 0) return;

        var ids = collected.Select(entry => entry.PortMappingId).ToList();
        var stored = await context.ProbeResults
            .Where(result => ids.Contains(result.PortMappingId))
            .ToDictionaryAsync(result => result.PortMappingId, cancellationToken);

        foreach (var (portMappingId, outcome) in collected)
        {
            if (!stored.TryGetValue(portMappingId, out var result))
            {
                context.ProbeResults.Add(new ProbeResult
                {
                    Id = Guid.NewGuid(),
                    PortMappingId = portMappingId,
                    Status = outcome.Status,
                    LatencyMs = outcome.LatencyMs,
                    CheckedAt = now,
                    ChangedAt = now
                });
                context.ProbeStatusChanges.Add(new ProbeStatusChange
                {
                    Id = Guid.NewGuid(),
                    PortMappingId = portMappingId,
                    OldStatus = ProbeStatuses.Unknown,
                    NewStatus = outcome.Status,
                    At = now
                });
                continue;
            }

            result.CheckedAt = now;
            result.LatencyMs = outcome.LatencyMs;

            if (string.Equals(result.Status, outcome.Status, StringComparison.Ordinal)) continue;

            context.ProbeStatusChanges.Add(new ProbeStatusChange
            {
                Id = Guid.NewGuid(),
                PortMappingId = portMappingId,
                OldStatus = result.Status,
                NewStatus = outcome.Status,
                At = now
            });
            result.Status = outcome.Status;
            result.ChangedAt = now;
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private async Task PruneAsync(DateTime now, CancellationToken cancellationToken)
    {
        var cutoff = now.AddHours(-options.Value.HistoryHours);

        if (context.Database.IsRelational())
        {
            await context.ProbeStatusChanges
                .Where(change => change.At < cutoff)
                .ExecuteDeleteAsync(cancellationToken);
            return;
        }

        // The in-memory provider used by the unit tests has no set-based delete.
        var expired = await context.ProbeStatusChanges
            .Where(change => change.At < cutoff)
            .ToListAsync(cancellationToken);

        if (expired.Count == 0) return;

        context.ProbeStatusChanges.RemoveRange(expired);
        await context.SaveChangesAsync(cancellationToken);
    }

    private sealed record Candidate(Guid PortMappingId, ProbeTarget Target);
}
