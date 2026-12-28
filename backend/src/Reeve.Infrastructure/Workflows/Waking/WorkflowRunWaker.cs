using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.BackendCluster;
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
            Deliver(waiter, dataJson, variables: null);
        }

        return [.. waiters.Select(waiter => waiter.ExecutionId).Distinct()];
    }

    public async Task<int> ReportAsync(
        Guid deviceId,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
        IWorkflowOwnerDeviceView ownerDeviceView,
        CancellationToken cancellationToken)
    {
        var values = ValuesByKey(deviceId, state);
        if (values.Count == 0)
        {
            return 0;
        }

        var waiters = await store.FindWaitersAsync(values.Keys, cancellationToken).ConfigureAwait(false);
        if (waiters.Count == 0)
        {
            return 0;
        }

        var viewing = await ownerDeviceView
            .RunsWhoseOwnerMayViewAsync([.. waiters.Select(waiter => waiter.ExecutionId).Distinct()], deviceId, cancellationToken)
            .ConfigureAwait(false);
        var published = 0;
        foreach (var waiter in waiters.Where(waiter => viewing.Contains(waiter.ExecutionId)))
        {
            Deliver(waiter, dataJson: null, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [WaitForPropertyBlockFactory.ValueVariable] = values[waiter.Key],
            });
            published++;
        }

        if (published < waiters.Count)
        {
            LogRunsNotWoken(logger, waiters.Count - published, deviceId);
        }

        return published;
    }

    public static string[] WakingProperties(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state) =>
        [.. state.Where(pair => TryReadWakingValue(pair.Value, out _)).Select(pair => pair.Key)];

    private static bool TryReadWakingValue(CanonicalCapabilityStateValue? held, [NotNullWhen(true)] out object? value) =>
        PropertyValues.TryToClr(held, out value) && (value is not double number || double.IsFinite(number));

    private static Dictionary<string, object> ValuesByKey(
        Guid deviceId, IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (property, held) in state)
        {
            if (!TryReadWakingValue(held, out var value))
            {
                continue;
            }

            values[$"{deviceId:D}/{property}"] = value;
        }

        return values;
    }

    private void Deliver(MachineRunWaiter waiter, string? dataJson, Dictionary<string, object?>? variables) =>
        calls.Deliver(
            cluster.Grains.GetGrain<IWorkflowRunGrain>(waiter.ExecutionId),
            waiter.ExecutionId,
            new WorkflowRunDelivery(waiter.Key, waiter.WaitSequence, dataJson, variables));

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Skipped} run(s) parked on device {DeviceId} were not woken: their workflow's owner may not view the device.")]
    private static partial void LogRunsNotWoken(ILogger logger, int skipped, Guid deviceId);
}
