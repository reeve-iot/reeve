using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Tests.Shared;

internal static class TestPluginBuilds
{
    public static PluginBuilds Over(IPluginFileLists lists, IPluginAssemblyHashes? hashes = null) =>
        new(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            hashes ?? new PluginAssemblyHashes(NullLogger<PluginAssemblyHashes>.Instance),
            lists,
            Options.Create(new PluginsOptions()),
            TimeProvider.System,
            NullLogger<PluginBuilds>.Instance);
}
