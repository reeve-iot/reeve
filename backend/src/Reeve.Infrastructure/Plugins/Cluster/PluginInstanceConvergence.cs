using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginInstanceConvergence
{
    Task<bool> RunAsync(PluginConfig config, CancellationToken superseded);
}

internal interface IPluginInstanceStarter
{
    IReadOnlyList<Guid> SelectInstancesNeedingRecovery(IEnumerable<(Guid Id, string PluginTypeId)> enabledInstances);

    bool TryRequestStart(Guid instanceId, out Task<PluginInstanceManager.LaneAnswer> completion);
}

internal sealed class PluginInstanceConvergence(
    IConfigView<PluginConfig> view,
    IPluginInstanceRowReconciler rowReconciler,
    IPluginInstanceStarter starter,
    PluginRuntimeRecords runtimeRecords,
    ILogger<PluginInstanceConvergence> logger) : IPluginInstanceConvergence
{
    public const string AggregateType = "plugin_instance";

    private PluginInstanceState? announced;

    public async Task<bool> RunAsync(PluginConfig config, CancellationToken superseded)
    {
        if (!await runtimeRecords.WaitForBootAsync(superseded).ConfigureAwait(false))
            return true;

        if (config.Instances.MembershipDiffers(announced))
        {
            runtimeRecords.NoteTargetableMayHaveChanged();
            announced = config.Instances;
        }

        return await WalkAsync(config.Instances, superseded).ConfigureAwait(false);
    }

    private async Task<bool> WalkAsync(PluginInstanceState state, CancellationToken superseded)
    {
        var settled = true;
        bool StillCurrent(Guid id) =>
            view.TryGet() is { } current
            && ReferenceEquals(current.Instances.KeyState(id), state.KeyState(id));

        var outcome = await rowReconciler.ReconcileFromStateAsync(state, StillCurrent, superseded).ConfigureAwait(false);
        settled &= outcome.Failed == 0;

        var enabled = state.Rows.Where(row => row.Value.IsEnabled).Select(row => (row.Key, row.Value.PluginTypeId)).ToList();
        var needingStart = starter.SelectInstancesNeedingRecovery(enabled);
        if (needingStart.Count == 0)
            return settled;
        foreach (var id in needingStart)
        {
            if (!StillCurrent(id))
                continue;
            try
            {
                if (starter.TryRequestStart(id, out var completion))
                    _ = ObserveStartAsync(id, completion);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                settled = false;
                logger.LogWarning(ex, "Plugin instance convergence: requesting the start of instance {InstanceId} failed; trying again later.", id);
            }
        }

        return settled;
    }

    private async Task ObserveStartAsync(Guid instanceId, Task<PluginInstanceManager.LaneAnswer> completion)
    {
        try
        {
            var answer = await completion.ConfigureAwait(false);
            if (answer.Result is CallResult.Failed { AwayPoolId: null })
            {
                logger.LogWarning(
                    answer.Failure?.SourceException,
                    "Plugin instance {InstanceId} did not start on its committed row; the recovery sweep tries again.", instanceId);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin instance {InstanceId} did not start on its committed row; the recovery sweep tries again.", instanceId);
        }
    }
}
