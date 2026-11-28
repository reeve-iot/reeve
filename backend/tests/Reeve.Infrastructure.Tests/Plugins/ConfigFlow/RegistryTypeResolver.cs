using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

internal sealed class RegistryTypeResolver(PluginRegistry registry) : IInstalledPluginTypeResolver
{
    public TimeSpan CatchUpTimeout => TimeSpan.FromSeconds(20);

    public Task<IPluginFactory> ResolveAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        Task.FromResult(registry.Find(pluginTypeId) ?? throw new PluginTypeNotFoundException(pluginTypeId));
}
