using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Infrastructure.Cluster;

public sealed class ClusterWorkloadAlertJob(
    IServiceScopeFactory scopeFactory,
    TimeProvider time,
    ILogger<ClusterWorkloadAlertJob> logger) : IOwnedJob
{
    public const string Key = "cluster-workload-alert";
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
                await RunOnceAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ClusterWorkloadAlertReconciler>()
                .ReconcileAsync(cancellationToken).ConfigureAwait(false);
            await scope.ServiceProvider.GetRequiredService<FailedWorkloadAlerts>()
                .ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Cluster and workload alert reconciliation failed; the next pass retries.");
        }
    }
}
