using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Workloads;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Infrastructure.Cluster.ReplicaStatus;

public sealed class ReplicaStatusAlertJob(
    ReplicaStatusAlertReconciler reconciler,
    ReplicaLivenessStamper stamper,
    ReplicaBootStatePruner pruner,
    IWorkloadSessionDiagnosticsPruner diagnosticsPruner,
    IOptions<CoordinationOptions> coordination,
    TimeProvider time,
    ILogger<ReplicaStatusAlertJob> logger) : IOwnedJob
{
    public const string Key = "replica-status-alert";
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan StampInterval = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private long nextStamp;
    private long nextPrune;

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        nextStamp = long.MinValue;
        nextPrune = long.MinValue;
        reconciler.ResetOwnership();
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
            await StepAsync("Replica status reconciliation", () => reconciler.ReconcileAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            var now = time.GetTimestamp();
            if (now >= nextStamp)
            {
                nextStamp = DeadlineAfter(now, StampInterval);
                await StepAsync("Replica liveness stamp", () => stamper.StampAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            }

            if (now < nextPrune)
                return;
            nextPrune = DeadlineAfter(now, PruneInterval);
            await StepAsync("Boot-state pruning",
                () => pruner.PruneAsync(coordination.Value.BootStateRetention, cancellationToken), cancellationToken).ConfigureAwait(false);
            await StepAsync("Gateway diagnostics pruning", () => diagnosticsPruner.PruneAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Replica status reconciliation failed; the next pass retries.");
        }
    }

    private long DeadlineAfter(long now, TimeSpan interval) =>
        now + (long)(interval.Ticks * ((double)time.TimestampFrequency / TimeSpan.TicksPerSecond));

    private async Task StepAsync(string name, Func<Task> step, CancellationToken cancellationToken)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "{Step} failed; the next pass retries.", name);
        }
    }
}
