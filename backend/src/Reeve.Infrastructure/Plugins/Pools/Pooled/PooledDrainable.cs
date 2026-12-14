using Reeve.PluginAbstractions.Reload;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledDrainable(IPooledInstance owner) : IPluginDrainable
{
    public async Task<byte[]?> CaptureStateAsync(CancellationToken ct)
    {
        var answer = await owner.CallAsync(
            DrainTargets.Capture,
            new InstanceRef(owner.InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.DrainState,
            PooledCallBudgets.DrainCapture,
            ct).ConfigureAwait(false);
        return answer.State;
    }

    public async Task RestoreStateAsync(byte[] state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        await owner.CallAsync(
            DrainTargets.Restore,
            new DrainRestoreRequest(owner.InstanceId, state),
            PoolPluginJson.Default.DrainRestoreRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            ct).ConfigureAwait(false);
    }
}
