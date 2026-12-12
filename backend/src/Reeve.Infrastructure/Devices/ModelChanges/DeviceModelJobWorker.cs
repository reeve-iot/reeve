using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceModelJobWorker(
    IServiceScopeFactory scopeFactory,
    IDeviceModelJobSignal signal,
    IOptions<CoordinationOptions> coordination,
    IOptions<DeviceModelOptions> options,
    ILogger<DeviceModelJobWorker> logger,
    ReplicaEligibility eligibility,
    IReplicaPhase phase) : BackgroundService
{
    private static readonly TimeSpan ClusterPoll = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxErrorBackoff = TimeSpan.FromSeconds(30);
    private static readonly string HostPrefix = Environment.MachineName + ":";
    private readonly string workerId = $"{HostPrefix}{Environment.ProcessId}:{Guid.NewGuid():N}";
    internal TimeSpan PollInterval { get; init; } = ClusterPoll;
    private readonly ReplicaEligibility _eligibility = eligibility;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var recovered = false;
            var loopFailures = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!recovered)
                    {
                        await RecoverOnStartupAsync(stoppingToken).ConfigureAwait(false);
                        recovered = true;
                    }
                    var worked = await RunOneAsync(stoppingToken).ConfigureAwait(false);
                    if (worked) { loopFailures = 0; continue; }
                    await WaitForWorkAsync(stoppingToken).ConfigureAwait(false);
                    loopFailures = 0;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    var backoff = ErrorBackoff(++loopFailures);
                    logger.LogError(ex, "Device model job loop failed {Failures} times in a row; retrying after {Backoff}.", loopFailures, backoff);
                    await Task.Delay(backoff, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RecoverOnStartupAsync(CancellationToken stoppingToken)
    {
        await using var startup = scopeFactory.CreateAsyncScope();
        await startup.ServiceProvider.GetRequiredService<IDeviceModelJobStore>()
            .RecoverOnStartupAsync(HostPrefix, coordination.Value.Clustered == true, stoppingToken).ConfigureAwait(false);
    }

    private async Task WaitForWorkAsync(CancellationToken stoppingToken)
    {
        var next = IsServing ? await NextWakeDelayAsync(stoppingToken).ConfigureAwait(false) : null;
        var idlePoll = coordination.Value.Clustered == true ? PollInterval : TimeSpan.FromMinutes(5);
        var timeout = next is null ? idlePoll : TimeSpan.FromTicks(Math.Min(next.Value.Ticks, idlePoll.Ticks));
        await signal.WaitAsync(timeout, stoppingToken).ConfigureAwait(false);
    }

    private bool IsServing => _eligibility.IsEligible && phase.Current == ReplicaPhase.Serving;

    private TimeSpan ErrorBackoff(int consecutiveFailures)
    {
        var first = options.Value.ErrorBackoff;
        var scaled = first.Ticks * Math.Pow(2, Math.Min(consecutiveFailures - 1, 16));
        return TimeSpan.FromTicks((long)Math.Min(scaled, Math.Max(first.Ticks, MaxErrorBackoff.Ticks)));
    }

    private async Task<TimeSpan?> NextWakeDelayAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceModelJobStore>()
            .GetNextWakeDelayAsync(cancellationToken).ConfigureAwait(false);
    }

    private static TimeSpan RetryDelay(int attempts) => TimeSpan.FromSeconds(Math.Min(3600, 5 * Math.Pow(2, Math.Min(attempts, 10))));

    internal async Task<bool> RunOneAsync(CancellationToken cancellationToken)
    {
        if (!IsServing) return false;
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDeviceModelJobStore>();
        await store.FailExpiredRedescribeAsync(cancellationToken).ConfigureAwait(false);
        var job = await store.TryClaimAsync(workerId, options.Value.LeaseDuration, cancellationToken).ConfigureAwait(false);
        if (job is null) return false;
        using var ownershipLost = new CancellationTokenSource();
        using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ownershipLost.Token);
        using var renewalCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewal = RenewLeaseAsync(job.Id, ownershipLost, renewalCancellation.Token);
        try
        {
            await RunJobAsync(scope, store, job, executionCancellation.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (ownershipLost.IsCancellationRequested)
        {
            logger.LogWarning("Stopped model job {JobId} after losing its lease.", job.Id);
        }
        catch (Exception ex)
        {
            if (executionCancellation.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogWarning(ex, "Stopped model job {JobId} after its execution was cancelled.", job.Id);
            }
            else
                await PersistFailureOutcomeAsync(scope, store, job, ex, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await renewalCancellation.CancelAsync().ConfigureAwait(false);
            try { await renewal.ConfigureAwait(false); }
            catch (OperationCanceledException) when (renewalCancellation.IsCancellationRequested) { }
            if (cancellationToken.IsCancellationRequested)
                await ReleaseClaimOnShutdownAsync(job).ConfigureAwait(false);
        }
        return true;
    }

    private async Task RunJobAsync(IServiceScope scope, IDeviceModelJobStore store, DeviceModelJob job,
        CancellationToken executionToken, CancellationToken cancellationToken)
    {
        if (job.Kind is DeviceModelJobKinds.Revalidate or DeviceModelJobKinds.Settle)
        {
            var revalidator = scope.ServiceProvider.GetRequiredService<IDeviceModelRevalidator>();
            var settle = job.Kind == DeviceModelJobKinds.Settle;
            await revalidator.RevalidateDeviceAsync(job.DeviceId,
                job.ModelEventId is null && !settle ? RevalidationMode.Passthrough : RevalidationMode.Structural,
                job.ModelEventId, settle ? null : job.ChangedKeys?.ToHashSet(), ModelScanKind.JobTableRow, executionToken).ConfigureAwait(false);
            await TryPersistCompletionAsync(store, job, DeviceModelJobStates.Done, null, job.ModelEventId, cancellationToken).ConfigureAwait(false);
        }
        else if (job.Kind == DeviceModelJobKinds.Collapse)
        {
            var eventId = await scope.ServiceProvider.GetRequiredService<IDeviceModelCollapseHandler>()
                .HandleAsync(job, executionToken).ConfigureAwait(false);
            await TryPersistCompletionAsync(store, job, DeviceModelJobStates.Done, null, eventId, cancellationToken).ConfigureAwait(false);
            await scope.ServiceProvider.GetRequiredService<ICollapseStuckAlerts>().ClearAsync(job, cancellationToken).ConfigureAwait(false);
        }
        else if (job.Kind == DeviceModelJobKinds.Redescribe)
            await scope.ServiceProvider.GetRequiredService<IDeviceModelRedescribeHandler>().HandleAsync(job, executionToken).ConfigureAwait(false);
        else
        {
            var delay = RetryDelay(job.Attempts);
            await store.ScheduleRetryAsync(job.Id, workerId, delay, cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Model job {JobId} has kind {Kind}, which this build does not run; it stays queued for {Delay}.", job.Id, job.Kind, delay);
        }
    
    }

    private async Task PersistFailureOutcomeAsync(IServiceScope scope, IDeviceModelJobStore store, DeviceModelJob job,
        Exception ex, CancellationToken cancellationToken)
    {
        try
        {
            if (job.Kind != DeviceModelJobKinds.Redescribe)
            {
                var delay = RetryDelay(job.Attempts);
                var outcome = await store.ScheduleRetryAsync(job.Id, workerId, delay, cancellationToken).ConfigureAwait(false);
                if (outcome == DeviceModelJobRetryOutcome.Merged)
                    logger.LogWarning(ex, "Model {Kind} job {JobId} failed and was merged into a queued job of its device.", job.Kind, job.Id);
                else
                    logger.LogWarning(ex, "Model {Kind} job {JobId} failed and will be retried after {Delay}.", job.Kind, job.Id, delay);
                if (job.Kind == DeviceModelJobKinds.Collapse && outcome == DeviceModelJobRetryOutcome.Requeued)
                    await scope.ServiceProvider.GetRequiredService<ICollapseStuckAlerts>().RaiseAsync(job, ex.Message, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var reason = ex is NotSupportedException ? "not-supported" : "handler-failed";
                await store.TryCompleteAsync(job.Id, workerId, DeviceModelJobStates.Failed, reason, job.ModelEventId, cancellationToken).ConfigureAwait(false);
                logger.LogWarning(ex, "Device model job {JobId} failed.", job.Id);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception persistenceError) { logger.LogError(persistenceError, "Could not persist failure outcome for model job {JobId}.", job.Id); }
    }

    private async Task ReleaseClaimOnShutdownAsync(DeviceModelJob job)
    {
        try
        {
            using var releaseScope = scopeFactory.CreateScope();
            var releaseStore = releaseScope.ServiceProvider.GetRequiredService<IDeviceModelJobStore>();
            if (await releaseStore.ReleaseClaimAsync(job.Id, workerId, CancellationToken.None).ConfigureAwait(false)) signal.Pulse();
        }
        catch (Exception ex) { logger.LogWarning(ex, "Could not release model job {JobId} during shutdown; its lease will expire.", job.Id); }
    }

    private async Task TryPersistCompletionAsync(IDeviceModelJobStore store, DeviceModelJob job, string state,
        string? reason, Guid? modelEventId, CancellationToken cancellationToken)
    {
        try { await store.TryCompleteAsync(job.Id, workerId, state, reason, modelEventId, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { logger.LogError(ex, "Could not persist completion for model job {JobId}; its lease will expire.", job.Id); }
    }

    private async Task RenewLeaseAsync(Guid jobId, CancellationTokenSource ownershipLost, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(options.Value.LeaseRenewalInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<IDeviceModelJobStore>();
                if (!await store.RenewLeaseAsync(jobId, workerId, options.Value.LeaseDuration, cancellationToken).ConfigureAwait(false))
                {
                    logger.LogWarning("Lease ownership was lost for model job {JobId}.", jobId);
                    await ownershipLost.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not renew lease for model job {JobId}; stopping work to avoid stale effects.", jobId);
                await ownershipLost.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
    }
}
