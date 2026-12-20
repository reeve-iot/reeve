using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

internal static class SupervisionManagers
{
    public static PluginInstanceManager Build(
        PluginRuntimeRecords records,
        IPooledInstances? pooled = null,
        IRemotePlugins? remote = null,
        IServiceScopeFactory? scopes = null,
        PluginRegistry? registry = null,
        IPluginInstanceRowStore? rows = null,
        TimeProvider? time = null) =>
        new(
            registry ?? new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            Options.Create(new PluginsOptions()),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            Substitute.For<IPluginDeviceOwnershipIndex>(),
            scopes ?? Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<ISystemClock>(),
            NullLogger<PluginInstanceManager>.Instance,
            TestDomainMetrics.Create(),
            rows ?? Substitute.For<IPluginInstanceRowStore>(),
            time ?? TimeProvider.System,
            new ReplicaEligibility(),
            Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance,
            runtimeRecords: records,
            poolHostRule: Reeve.Tests.Shared.FixedPooledCopyRule.Never(),
            assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions()), Substitute.For<IServiceScopeFactory>(), Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance),
            pooledTypes: Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(),
            assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance),
            remotePlugins: remote is null ? Reeve.Tests.Shared.NoRemotePlugins.Lookup : () => remote,
            pooledInstances: pooled);
}
