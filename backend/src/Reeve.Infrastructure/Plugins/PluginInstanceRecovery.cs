using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstanceRecovery(PluginInstanceManager owner)
{
    private ILogger Logger => owner.Logger;

    internal async Task<int> RecoverEnabledInstancesAsync(CancellationToken cancellationToken)
    {
        if (!owner.RuntimeRecords.IsBootFinished)
        {
            return 0;
        }

        var enabledInstances = await owner.InstanceRows.LoadEnabledAsync(cancellationToken).ConfigureAwait(false);

        var needingRecovery = owner.SelectInstancesNeedingRecovery(enabledInstances);
        return RequestRecoveryStarts(needingRecovery, cancellationToken);
    }

    internal async Task<int> RecoverInstancesAsync(Func<string, bool> ofPluginType, CancellationToken cancellationToken)
    {
        if (!await owner.RuntimeRecords.WaitForBootAsync(cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        var enabledInstances = await owner.InstanceRows.LoadEnabledAsync(cancellationToken).ConfigureAwait(false);
        var ofType = enabledInstances.Where(instance => ofPluginType(instance.PluginTypeId)).ToList();
        var due = owner.SelectInstancesNeedingRecovery(ofType).ToHashSet();
        var runsInPoolByType = ofType
            .Where(instance => due.Contains(instance.Id))
            .Select(instance => instance.PluginTypeId)
            .Distinct()
            .ToDictionary(
                pluginTypeId => pluginTypeId,
                pluginTypeId => PluginInstanceManager.RunsInPool(
                    owner.ResolveAssemblyPathAndPin(pluginTypeId), owner.Registry.FindRegistered(pluginTypeId)));
        var waiting = ofType
            .Where(instance => due.Contains(instance.Id) && runsInPoolByType[instance.PluginTypeId])
            .Select(instance => instance.Id)
            .Distinct()
            .ToList();
        return RequestRecoveryStarts(waiting, cancellationToken);
    }

    private int RequestRecoveryStarts(IReadOnlyList<Guid> instanceIds, CancellationToken cancellationToken)
    {
        var requested = 0;
        foreach (var instanceId in instanceIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previousReason = owner.FaultedPlugins.TryGetValue(instanceId, out var fault) ? fault.ErrorMessage : null;
            var noPoolReported = owner.RecoveryBackoff.IsNoPoolReported(instanceId);
            if (!owner.TryRequestStart(instanceId, out var completion))
                continue;
            var reattemptLevel = noPoolReported ? LogLevel.Debug : LogLevel.Warning;
            if (Logger.IsEnabled(reattemptLevel))
            {
                Logger.Log(
                    reattemptLevel,
                    "Enabled plugin instance {InstanceId} is not running on this replica (reason: {Reason}); re-attempting start.",
                    instanceId, previousReason ?? "never registered");
            }
            requested++;
            _ = ObserveRecoveryAsync(instanceId, completion);
        }

        return requested;
    }

    private async Task ObserveRecoveryAsync(Guid instanceId, Task<PluginInstanceManager.LaneAnswer> completion)
    {
        try
        {
            var answer = await completion.ConfigureAwait(false);
            switch (answer.Result)
            {
                case CallResult.Ok:
                    PluginInstanceManager.LogRecoveredPreviouslyStrandedPluginInstance(Logger, instanceId);
                    break;
                case CallResult.Failed:
                    LogRecoveryFailedAgain(instanceId, answer.Failure?.SourceException);
                    break;
                case CallResult.Cancelled:
                case CallResult.Refused { Kind: RefusalKind.Stopping }:
                case CallResult.NotStarted:
                case CallResult.NotApplicable:
                    PluginInstanceManager.LogRecoveryStartEndedWithoutStart(Logger, instanceId);
                    break;
            }
        }
        catch (Exception ex)
        {
            LogRecoveryFailedAgain(instanceId, ex);
        }
    }

    private void LogRecoveryFailedAgain(Guid instanceId, Exception? failure)
    {
        if (failure is not null && Pools.Pooled.PooledCallFailures.MetNoPool(failure))
        {
            PluginInstanceManager.LogRecoveryStartMetNoPool(Logger, failure, instanceId);
            return;
        }

        if (owner.RecoveryBackoff.RetryAt(instanceId) is { } retryAt)
            Logger.LogWarning(failure, "Recovery start for plugin instance {InstanceId} failed again; the next retry is due at {RetryAtUtc}.",
                instanceId, retryAt);
        else
            Logger.LogWarning(failure, "Recovery start for plugin instance {InstanceId} failed again; the next sweep retries it.", instanceId);
    }
}
