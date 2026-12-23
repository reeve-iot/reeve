using Reeve.PluginAbstractions.Reload;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class DrainEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        handlers.Handle(
            DrainTargets.Capture,
            json.InstanceRef,
            json.DrainState,
            async (request, _, cancellationToken) =>
            {
                var drainable = instances.ContractOf<IPluginDrainable>(request.InstanceId);
                var state = await instances.InvokePluginAsync(request.InstanceId, async token => await drainable.CaptureStateAsync(token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                return new DrainState(state);
            });
        handlers.Handle(
            DrainTargets.Restore,
            json.DrainRestoreRequest,
            PoolProtocolJson.Default.PoolEmpty,
            async (request, _, cancellationToken) =>
            {
                var drainable = instances.ContractOf<IPluginDrainable>(request.InstanceId);
                await instances.InvokePluginAsync(request.InstanceId, async token => await drainable.RestoreStateAsync(request.State, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                return new PoolEmpty();
            });
    }
}
