using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledNavigationProvider(IPooledInstance owner) : IPluginNavigationProvider
{
    public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries =>
        owner.Menu.Read().Navigation?
            .Select(entry => new PluginNavEntryDescriptor(PoolCallLimits.CutMessage(entry.Label), PoolCallLimits.CutMessage(entry.ViewId), PoolCallLimits.CutMessage(entry.Icon)))
            .ToList() ?? [];
}
