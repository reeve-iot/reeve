using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledDiscoveryProvider(IPooledInstance owner) : IDiscoveryProvider
{
    public string ProviderType => owner.Facts.DiscoveryProviderType!;

    public async Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct)
    {
        var answer = await owner.CallAsync(
            DiscoveryTargets.Discover,
            new InstanceRef(owner.InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.Candidates,
            PooledCallBudgets.Discovery,
            ct).ConfigureAwait(false);
        return [.. answer.Items.Select(item => new DiscoveredCandidate(
            PoolCallLimits.CutMessage(item.Type),
            PoolCallLimits.CutMessage(item.Identifier),
            PoolCallLimits.CutMessage(item.SuggestedPluginTypeId),
            PoolJsonValues.ToClr(item.Metadata)!))];
    }
}
