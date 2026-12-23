using Reeve.Application.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public interface IInstalledPluginTypeResolver
{
    Task<IPluginFactory> ResolveAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed class InstalledPluginTypeResolver(PluginRegistry registry, IPluginTypeView types) : IInstalledPluginTypeResolver
{
    public async Task<IPluginFactory> ResolveAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var typeId = pluginTypeId.Trim();
        if (registry.Find(typeId) is { } loaded)
            return loaded;

        await types.RefreshAsync(cancellationToken).ConfigureAwait(false);
        return registry.Find(typeId)
            ?? throw (registry.RefusalOf(typeId) is null
                ? new PluginTypeNotFoundException(pluginTypeId)
                : new PluginTypeNotRunnableHereException(pluginTypeId));
    }
}
