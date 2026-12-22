using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;

namespace Reeve.Tests.Shared;

internal static class TestPluginInstanceManagers
{
    public static PluginInstanceManager Build(
        PluginRuntimeRecords? records = null,
        IPooledInstances? pooled = null,
        IRemotePlugins? remote = null,
        IServiceScopeFactory? scopes = null,
        PluginRegistry? registry = null,
        IPluginInstanceRowStore? rows = null,
        TimeProvider? time = null,
        IPluginAssemblyPaths? paths = null,
        IPooledPluginTypes? types = null,
        ReplicaEligibility? eligibility = null,
        ILogger<PluginInstanceManager>? logger = null,
        IPluginGenerationGuard? generationGuard = null,
        IHostApplicationLifetime? lifetime = null)
    {
        var scopeFactory = scopes ?? Substitute.For<IServiceScopeFactory>();
        return new PluginInstanceManager(
            registry ?? EmptyRegistry(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            scopeFactory,
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<ISystemClock>(),
            logger ?? NullLogger<PluginInstanceManager>.Instance,
            rows ?? Substitute.For<IPluginInstanceRowStore>(),
            time ?? TimeProvider.System,
            eligibility ?? new ReplicaEligibility(),
            generationGuard ?? PermissivePluginGenerationGuard.Instance,
            records ?? TestPluginRuntimeRecords.Create(),
            paths ?? new InstalledAssemblyPaths(
                Options.Create(new PluginsOptions()), scopeFactory, HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance),
            types ?? Substitute.For<IPooledPluginTypes>(),
            FixedPooledCopyRule.Never(),
            remote is null ? NoRemotePlugins.Lookup : () => remote,
            pooled ?? Substitute.For<IPooledInstances>(),
            lifetime: lifetime);
    }

    public static PluginRegistry EmptyRegistry(params string[] instanceless) => new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
        instancelessPluginTypeIds: new HashSet<string>(instanceless, StringComparer.OrdinalIgnoreCase));
}
