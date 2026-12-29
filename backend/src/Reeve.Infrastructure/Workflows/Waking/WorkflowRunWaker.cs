using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Waking;

internal sealed partial class WorkflowRunWaker(
    IMachineRunStore store,
    IBackendCluster cluster,
    WorkflowRunCalls calls,
    ILogger<WorkflowRunWaker> logger) : IWorkflowRunWaker
{
    public async Task<IReadOnlyList<Guid>> FireAsync(
        Guid triggerId,
        Func<IReadOnlyDictionary<string, object?>?> payload,
        Func<CancellationToken, Task<bool>> shouldWake,
        CancellationToken cancellationToken)
    {
        var waiters = await store.FindWaitersAsync([triggerId.ToString("D")], cancellationToken).ConfigureAwait(false);
        if (waiters.Count == 0 || !await shouldWake(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var data = payload();
        var dataJson = data is null ? null : JsonSerializer.Serialize(data);
        foreach (var waiter in waiters)
        {
            Deliver(waiter.ExecutionId, waiter.Key, waiter.WaitSequence, dataJson, variables: null);
        }

        return [.. waiters.Select(waiter => waiter.ExecutionId).Distinct()];
    }

    public async Task<int> ReportAsync(
        Guid deviceId,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
        IReadOnlyList<WaitingRun> waitingRuns,
        IWorkflowOwnerDeviceView ownerDeviceView,
        CancellationToken cancellationToken)
    {
        if (waitingRuns.Count == 0)
        {
            return 0;
        }

        var woken = new List<(WaitingRun Run, object Value)>();
        foreach (var run in waitingRuns)
        {
            if (state.TryGetValue(run.Property, out var held) && PropertyWakes.TryReadWakingValue(held, out var value))
            {
                woken.Add((run, value));
            }
        }

        if (woken.Count == 0)
        {
            return 0;
        }

        var viewing = await ownerDeviceView
            .OwnersWhoMayViewAsync([.. woken.Select(pair => pair.Run.OwnerId).Distinct()], deviceId, cancellationToken)
            .ConfigureAwait(false);
        var published = 0;
        foreach (var (run, value) in woken.Where(pair => viewing.Contains(pair.Run.OwnerId)))
        {
            Deliver(
                run.ExecutionId, PropertyWaitKey.Of(deviceId, run.Property), run.WaitSequence, dataJson: null,
                PropertyWakes.Variables(value));
            published++;
        }

        if (published < woken.Count)
        {
            LogRunsNotWoken(logger, woken.Count - published, deviceId);
        }

        return published;
    }

    private void Deliver(Guid executionId, string key, long waitSequence, string? dataJson, Dictionary<string, object?>? variables) =>
        calls.Deliver(
            cluster.Grains.GetGrain<IWorkflowRunGrain>(executionId),
            executionId,
            new WorkflowRunDelivery(key, waitSequence, dataJson, variables));

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Skipped} run(s) parked on device {DeviceId} were not woken: their workflow's owner may not view the device.")]
    private static partial void LogRunsNotWoken(ILogger logger, int skipped, Guid deviceId);
}
