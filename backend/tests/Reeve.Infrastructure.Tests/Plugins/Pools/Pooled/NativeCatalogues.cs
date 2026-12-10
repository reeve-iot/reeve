using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal static class NativeCatalogues
{
    public static PooledPluginFactories InertFactories()
    {
        var replicas = NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolReplicas>();
        return PooledFactories.FactoriesOver(
            replicas, new Reeve.Infrastructure.Plugins.Pools.PoolCalls(() => replicas, TestPoolLaunches.Child()), new PooledBindings(), TimeProvider.System);
    }

    public static NativePluginCatalogue Over(PluginsOptions options) => Over(options, EmptyInstallRecords.Scopes());

    public static NativePluginCatalogue Over(PluginsOptions options, Microsoft.Extensions.DependencyInjection.IServiceScopeFactory scopes)
    {
        var loader = new InstalledPluginFiles(
            NullLogger<InstalledPluginFiles>.Instance, scopes, Options.Create(options), HostRuntimeVersion.Current, new DatabaseTrustedKeysSource(scopes));
        return new NativePluginCatalogue(loader, NullLogger<InstalledPluginFiles>.Instance, HostRuntimeVersion.Current, options);
    }
}
