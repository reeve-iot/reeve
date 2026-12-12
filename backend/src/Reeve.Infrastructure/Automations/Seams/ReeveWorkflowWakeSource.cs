using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed partial class ReeveWorkflowWakeSource(
    IWorkflowSuspensionResumeStore store,
    ILogger<ReeveWorkflowWakeSource> logger) : IWorkflowSuspensionWakeSource
{
    internal const int ScanPageSize = 500;

    private readonly ConcurrentDictionary<Guid, Func<WorkflowSuspensionWake, CancellationToken, Task>> subscribers =
        new();

    public IDisposable Subscribe(Func<WorkflowSuspensionWake, CancellationToken, Task> onWake)
    {
        ArgumentNullException.ThrowIfNull(onWake);

        var id = Guid.NewGuid();
        subscribers[id] = onWake;
        return new Subscription(this, id);
    }

    internal async Task<IReadOnlyList<Guid>> WakeAndNameRunsWaitingForAsync(
        string triggerId, IReadOnlyDictionary<string, object?>? payload, CancellationToken cancellationToken)
        => await WakeAndNameRunsWaitingForAsync(triggerId, () => payload, cancellationToken).ConfigureAwait(false);

    internal async Task<IReadOnlyList<Guid>> WakeAndNameRunsWaitingForAsync(
        string triggerId, Func<IReadOnlyDictionary<string, object?>?> payloadFactory, CancellationToken cancellationToken)
        => await WakeAndNameRunsWaitingForAsync(triggerId, payloadFactory, _ => Task.FromResult(true), cancellationToken)
            .ConfigureAwait(false);

    internal async Task<IReadOnlyList<Guid>> WakeAndNameRunsWaitingForAsync(
        string triggerId,
        Func<IReadOnlyDictionary<string, object?>?> payloadFactory,
        Func<CancellationToken, Task<bool>> shouldWake,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(triggerId))
            return [];

        if (subscribers.IsEmpty)
        {
            logger.LogWarning(
                "No waker is listening, so the fire of trigger {TriggerId} woke nobody; a run parked on it "
                + "did not get this fire.", triggerId);
            return [];
        }

        var key = WorkflowDependencyKeys.TriggerIdPrefix + triggerId;

        var published = new List<Guid>();
        var cursor = WorkflowSuspensionScanCursor.Start;
        var gate = new LazyWakeGate(shouldWake, payloadFactory);

        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            var page = await store
                .ScanParkedWaitsByDependencyKeyAsync(key, cursor, ScanPageSize, cancellationToken)
                .ConfigureAwait(false);

            foreach (var wait in page.Waits)
            {
                if (wait.Kind != WorkflowSuspensionKind.WaitForTrigger || !wait.DependencyKeys.Contains(key))
                    continue;

                if (!await gate.AllowsWakeAsync(cancellationToken).ConfigureAwait(false))
                    return published;

                Publish(new WorkflowSuspensionWake
                {
                    SuspensionId = wait.SuspensionId,
                    ExecutionLogId = wait.ExecutionLogId,
                    Reason = WorkflowSuspensionWakeReasons.Trigger,
                    Data = gate.Payload()
                }, cancellationToken);
                published.Add(wait.ExecutionLogId);
            }

            cursor = page.NextCursor;
        }
        while (cursor != WorkflowSuspensionScanCursor.Start);

        return published;
    }

    public async Task<int> WakeRunsWaitingOnPropertiesAsync(
        Guid deviceId,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
        IWorkflowOwnerDeviceView ownerDeviceView,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(ownerDeviceView);

        if (subscribers.IsEmpty)
        {
            LogNoWakerListening(logger, deviceId);
            return 0;
        }

        var deviceKey = WorkflowDependencyKeys.PredicatePrefix + deviceId.ToString("D");
        var propertyPrefix = deviceKey + "/";
        var satisfiable = new List<(WorkflowParkedWait Wait, object Value)>();
        var cursor = WorkflowSuspensionScanCursor.Start;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            var page = await store
                .ScanParkedWaitsByDependencyKeyAsync(deviceKey, cursor, ScanPageSize, cancellationToken)
                .ConfigureAwait(false);

            foreach (var wait in page.Waits)
            {
                if (PropertyOf(wait, propertyPrefix) is not { } key
                    || !state.TryGetValue(key, out var held)
                    || !PropertyValues.TryToClr(held, out var value)
                    || value is double number && !double.IsFinite(number))
                    continue;

                satisfiable.Add((wait, value));
            }

            cursor = page.NextCursor;
        }
        while (cursor != WorkflowSuspensionScanCursor.Start);

        if (satisfiable.Count == 0)
            return 0;

        var viewing = await ownerDeviceView
            .RunsWhoseOwnerMayViewAsync(satisfiable.Select(item => item.Wait.ExecutionLogId).Distinct().ToArray(), deviceId, cancellationToken)
            .ConfigureAwait(false);
        var published = 0;
        foreach (var (wait, value) in satisfiable)
        {
            if (!viewing.Contains(wait.ExecutionLogId))
                continue;

            Publish(new WorkflowSuspensionWake
            {
                SuspensionId = wait.SuspensionId,
                ExecutionLogId = wait.ExecutionLogId,
                Reason = WorkflowSuspensionWakeReasons.Poll,
                Variables = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [WaitForPropertyBlockFactory.ValueVariable] = value
                }
            }, cancellationToken);
            published++;
        }

        if (published < satisfiable.Count)
            LogRunsNotWoken(logger, satisfiable.Count - published, deviceId);

        return published;
    }

    private string? PropertyOf(WorkflowParkedWait wait, string propertyPrefix)
    {
        string? property = null;
        foreach (var key in wait.DependencyKeys)
        {
            if (!key.StartsWith(propertyPrefix, StringComparison.Ordinal))
                continue;
            if (property is not null)
            {
                logger.LogWarning(
                    "Suspension {SuspensionId} is parked on more than one property of one device; no report wakes it.",
                    wait.SuspensionId);
                return null;
            }
            property = key[propertyPrefix.Length..];
        }
        return property;
    }

    internal static void SayTheWakeFailed(ILogger logger, Exception exception, Guid triggerId) =>
        logger.LogWarning(exception,
            "Waking the runs parked on trigger {TriggerId} failed; a run it did not reach did not get this fire.", triggerId);

    private void Publish(WorkflowSuspensionWake wake, CancellationToken cancellationToken)
    {
        var suspensionId = wake.SuspensionId!.Value;
        foreach (var subscriber in subscribers.Values)
        {
            try
            {
                Observe(subscriber(wake, cancellationToken), suspensionId);
            }
            catch (Exception ex)
            {
                Failed(ex, suspensionId);
            }
        }
    }

    private void Observe(Task wake, Guid suspensionId)
    {
        if (wake.IsCompletedSuccessfully)
            return;

        _ = wake.ContinueWith(
            finished => Failed(finished.Exception!, suspensionId),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Failed(Exception ex, Guid suspensionId) =>
        logger.LogWarning(ex, "A wake for suspension {SuspensionId} was not delivered.", suspensionId);

    private sealed class LazyWakeGate(
        Func<CancellationToken, Task<bool>> shouldWake,
        Func<IReadOnlyDictionary<string, object?>?> payloadFactory)
    {
        private IReadOnlyDictionary<string, object?>? payload;
        private bool payloadBuilt;
        private bool wakeAllowed;
        private bool wakeChecked;

        public ValueTask<bool> AllowsWakeAsync(CancellationToken cancellationToken) =>
            wakeChecked ? new ValueTask<bool>(wakeAllowed) : CheckAsync(cancellationToken);

        public IReadOnlyDictionary<string, object?>? Payload()
        {
            if (!payloadBuilt)
            {
                payload = payloadFactory();
                payloadBuilt = true;
            }

            return payload;
        }

        private async ValueTask<bool> CheckAsync(CancellationToken cancellationToken)
        {
            wakeAllowed = await shouldWake(cancellationToken).ConfigureAwait(false);
            wakeChecked = true;
            return wakeAllowed;
        }
    }

    private sealed class Subscription(ReeveWorkflowWakeSource source, Guid id) : IDisposable
    {
        public void Dispose() => source.subscribers.TryRemove(id, out _);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "No waker is listening, so the report of device {DeviceId} woke nobody.")]
    private static partial void LogNoWakerListening(ILogger logger, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Skipped} run(s) parked on device {DeviceId} were not woken: their workflow's owner may not view the device.")]
    private static partial void LogRunsNotWoken(ILogger logger, int skipped, Guid deviceId);
}
