using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPluginTypeDescriptorStore
{
    Task<PluginTypeDescriptor?> FindAsync(string pluginTypeId, string assemblySha256, CancellationToken cancellationToken);

    Task SaveAsync(PluginTypeDescriptor descriptor, string assemblySha256, CancellationToken cancellationToken);
}
