using Reeve.PluginAbstractions.Devices;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class RemovalEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        handlers.Handle(
            RemovalTargets.Describe,
            json.RemovalDescribeRequest,
            json.RemovalNotice,
            async (request, _, cancellationToken) =>
            {
                var handler = instances.ContractOf<IDeviceSourceRemovalHandler>(request.InstanceId);
                var text = await instances.InvokePluginAsync(
                    request.InstanceId,
                    _ => Task.FromResult(handler.DescribeSourceRemoval(request.SourceId)),
                    cancellationToken).ConfigureAwait(false);
                return new RemovalNotice(text);
            });
        handlers.Handle(
            RemovalTargets.Removed,
            json.SourcesRemovedRequest,
            PoolProtocolJson.Default.PoolEmpty,
            async (request, _, cancellationToken) =>
            {
                var handler = instances.ContractOf<IDeviceSourceRemovalHandler>(request.InstanceId);
                await instances.InvokePluginAsync(
                    request.InstanceId,
                    token => handler.OnSourcesRemovedAsync(new DeviceSourcesRemovedNotice(request.RemovedSourceIds, request.RemainingSourceIds, request.ActorUserId), token),
                    cancellationToken).ConfigureAwait(false);
                return new PoolEmpty();
            });
    }
}
