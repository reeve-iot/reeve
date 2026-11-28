using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed class WorkloadSessionReconcileService(
    RedisWorkloadSessionRegistry registry,
    IServiceScopeFactory scopeFactory,
    IWorkloadClock clock,
    IOptions<WorkloadGatewayOptions> options,
    ILogger<WorkloadSessionReconcileService> logger) : BackgroundService
{
    private readonly WorkloadGatewayOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Workload session reconcile loop started (interval {Interval}).", _options.PresenceSweepInterval);

        using var timer = new PeriodicTimer(_options.PresenceSweepInterval);
        do
        {
            try
            {
                await registry.ReconcileLocalSessionsAsync(stoppingToken).ConfigureAwait(false);
                await SweepStaleCommandsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Workload session reconcile tick failed.");
            }
        } while (await SafeWaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private async Task SweepStaleCommandsAsync(CancellationToken cancellationToken)
    {
        var cutoff = clock.UtcNow - _options.CompletedCommandRetention;
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkloadCommandStore>();
        var removed = await store.DeleteStaleAsync(cutoff, cancellationToken).ConfigureAwait(false);
        if (removed > 0)
        {
            logger.LogDebug("Workload command retention sweep removed {Count} rows older than {Cutoff:o}.", removed, cutoff);
        }
    }

    private static async Task<bool> SafeWaitAsync(PeriodicTimer timer, CancellationToken token)
    {
        try
        {
            return await timer.WaitForNextTickAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
