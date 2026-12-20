using AuditNode.Infrastructure.Runtime;
using Microsoft.Extensions.Options;

namespace AuditNode.API.Services;

/// <summary>
/// Runs one probe round per <c>RuntimeProbe:IntervalSeconds</c>. Each round runs in its own scope
/// because a hosted service outlives a request, and a failed round is retried on the next tick
/// instead of stopping the API.
/// </summary>
public sealed class RuntimeProbeService(
    IServiceScopeFactory scopeFactory,
    IOptions<RuntimeProbeOptions> options,
    TimeProvider timeProvider,
    ILogger<RuntimeProbeService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.RunProber)
        {
            logger.LogInformation(
                "Runtime probing is off on this instance: RuntimeProbe:RunProber is false");
            return;
        }

        if (settings.AllowedRanges.Length == 0)
        {
            logger.LogInformation("Runtime probing is off: RuntimeProbe:AllowedRanges lists no range");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.IntervalSeconds), timeProvider);

        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var round = scope.ServiceProvider.GetRequiredService<RuntimeProbeRound>();
                var probed = await round.RunOnceAsync(stoppingToken);
                if (probed > 0) logger.LogInformation("Probed {Count} port mappings", probed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Runtime probe round failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
