using Reeve.Application.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public interface IInstalledPluginTypeResolver
{
    Task<IPluginFactory> ResolveAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed class InstalledPluginTypeResolver(PluginRegistry registry) : IInstalledPluginTypeResolver
{
    public Task<IPluginFactory> ResolveAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var typeId = pluginTypeId.Trim();
        return registry.Find(typeId) is { } loaded
            ? Task.FromResult(loaded)
            : Task.FromException<IPluginFactory>(registry.RefusalOf(typeId) is null
                ? new PluginTypeNotFoundException(pluginTypeId)
                : new PluginTypeNotRunnableHereException(pluginTypeId));
    }
}
