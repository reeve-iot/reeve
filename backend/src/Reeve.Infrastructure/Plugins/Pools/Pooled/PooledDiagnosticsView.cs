using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledDiagnosticsView(IPooledInstance owner) : IPluginDiagnosticsView
{
    public async Task<DiagnosticsViewDescriptor?> BuildViewAsync(CancellationToken ct)
    {
        var answer = await owner.CallAsync(
            DiagnosticsTargets.View,
            new InstanceRef(owner.InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.DiagnosticsViewAnswer,
            PooledDeadlines.Over(owner.ContractBound),
            ct).ConfigureAwait(false);
        return answer.View;
    }
}
