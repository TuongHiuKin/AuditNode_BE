using AuditNode.Infrastructure.Data;
using AuditNode.Infrastructure.Services;
using Microsoft.Extensions.Options;

namespace AuditNode.API.Services;

/// <summary>
/// Runs the refresh-token purge on the configured interval. The work happens in its own scope
/// because a hosted service outlives a request.
/// </summary>
public sealed class RefreshTokenCleanupService(
    IServiceScopeFactory scopeFactory,
    IOptions<RefreshTokenCleanupOptions> options,
    TimeProvider timeProvider,
    ILogger<RefreshTokenCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.Interval, timeProvider);

        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var context = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
                var deleted = await RefreshTokenCleanup.PurgeExpiredAsync(
                    context, timeProvider.GetUtcNow(), options.Value.Retention, stoppingToken);
                if (deleted > 0)
                    logger.LogInformation("Deleted {Count} expired refresh tokens", deleted);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // A maintenance job must never take the API down; the next tick retries.
                logger.LogWarning(exception, "Refresh token cleanup failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
