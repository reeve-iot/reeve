using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Adapters;

internal sealed class PooledCheckpointSource(IPooledInstance owner) : IAdapterObservationCheckpointSource
{
    public async ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var answer = await owner.CallAsync(
            AdapterTargets.CheckpointCreate,
            new CheckpointRequest(owner.InstanceId, instance),
            PoolPluginJson.Default.CheckpointRequest,
            PoolPluginJson.Default.CheckpointAnswer,
            owner.Budgets.ObservationHandover,
            ct).ConfigureAwait(false);
        return answer.Checkpoint is { } checkpoint ? AdapterObservationWireMapping.ToSdk(checkpoint) : null;
    }

    public async ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(checkpointJson);
        await owner.CallAsync(
            AdapterTargets.CheckpointRestore,
            new CheckpointRestoreRequest(owner.InstanceId, instance, checkpointJson),
            PoolPluginJson.Default.CheckpointRestoreRequest,
            PoolProtocolJson.Default.PoolEmpty,
            owner.Budgets.ObservationHandover,
            ct).ConfigureAwait(false);
    }
}
