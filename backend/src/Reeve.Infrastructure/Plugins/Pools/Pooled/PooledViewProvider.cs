using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledViewProvider(IPooledInstance owner) : IPluginViewProvider
{
    public IReadOnlyCollection<PluginViewDescriptor> Views =>
        owner.Menu.Read().Views?.Select(view => new PluginViewDescriptor(PoolCallLimits.CutMessage(view.ViewId), PoolCallLimits.CutMessage(view.Label))).ToList() ?? [];

    public async Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
    {
        var answer = await owner.CallAsync(
            ViewTargets.Build,
            new ViewBuildRequest(owner.InstanceId, viewId),
            PoolPluginJson.Default.ViewBuildRequest,
            PoolPluginJson.Default.ViewAnswer,
            PooledDeadlines.Over(owner.ContractBound),
            ct).ConfigureAwait(false);
        return answer.Content;
    }
}
