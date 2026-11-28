using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Infrastructure.Cluster;

public sealed class ReplicaIdConflictAlertJob(
    ReplicaIdConflictAlertReconciler reconciler,
    TimeProvider timeProvider,
    ILogger<ReplicaIdConflictAlertJob> logger) : IOwnedJob
{
    public const string Key = "replica-id-conflict-alert";
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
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
            await reconciler.ReconcileAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Replica id conflict reconciliation failed; the next pass retries.");
        }
    }
}
