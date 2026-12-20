using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class ObservationEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;
        handlers.Handle(
            AdapterTargets.Observe,
            json.ObserveRequest,
            empty,
            async (request, _, cancellationToken) =>
            {
                var consumer = instances.ContractOf<IAdapterObservationConsumer>(request.InstanceId);
                var observation = AdapterObservationWireMapping.ToSdk(request.Observation);
                await instances.InvokePluginAsync(request.InstanceId, async token => await consumer.ObserveAsync(observation, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                return new PoolEmpty();
            });
        handlers.Handle(
            AdapterTargets.Gap,
            json.ObservationGapRequest,
            empty,
            async (request, _, cancellationToken) =>
            {
                var consumer = instances.ContractOf<IAdapterObservationConsumer>(request.InstanceId);
                var gap = new AdapterObservationGap(request.Instance, AdapterObservationWireMapping.ToSdk(request.Reason));
                await instances.InvokePluginAsync(request.InstanceId, async token => await consumer.OnObservationGapAsync(gap, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                return new PoolEmpty();
            });
        handlers.Handle(
            AdapterTargets.CheckpointCreate,
            json.CheckpointRequest,
            json.CheckpointAnswer,
            async (request, _, cancellationToken) =>
            {
                var source = instances.ContractOf<IAdapterObservationCheckpointSource>(request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    async token =>
                    {
                        var checkpoint = await source.CreateCheckpointAsync(request.Instance, token).ConfigureAwait(false);
                        return new CheckpointAnswer(checkpoint is null ? null : AdapterObservationWireMapping.ToWire(checkpoint));
                    },
                    cancellationToken).ConfigureAwait(false);
            });
        handlers.Handle(
            AdapterTargets.CheckpointRestore,
            json.CheckpointRestoreRequest,
            empty,
            async (request, _, cancellationToken) =>
            {
                var source = instances.ContractOf<IAdapterObservationCheckpointSource>(request.InstanceId);
                await instances.InvokePluginAsync(request.InstanceId, async token => await source.RestoreCheckpointAsync(request.Instance, request.CheckpointJson, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                return new PoolEmpty();
            });
    }
}
