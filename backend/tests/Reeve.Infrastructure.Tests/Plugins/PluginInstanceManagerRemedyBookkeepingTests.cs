using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins.Validation;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceManagerRemedyBookkeepingTests
{
    private static PluginInstanceManager BuildManager() => new(
        new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
        Options.Create(new PluginsOptions()),
        new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
        new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
        new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
        Substitute.For<IPluginDeviceOwnershipIndex>(),
        Substitute.For<IServiceScopeFactory>(),
        NullLoggerFactory.Instance,
        Substitute.For<IPluginHostServicesFactory>(),
        Substitute.For<IPluginSystemUserResolver>(),
        Substitute.For<ISystemClock>(),
        NullLogger<PluginInstanceManager>.Instance,
        TestDomainMetrics.Create(),
        Substitute.For<IPluginPreflightValidator>(),
        Substitute.For<ICompatibilityEnforcer>(),
        Substitute.For<IPluginInstanceRowStore>(),
        TimeProvider.System,
        new Reeve.Infrastructure.Cluster.ReplicaEligibility(),
        Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
        assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions()), Substitute.For<IServiceScopeFactory>(), Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));

    [Fact]
    public void A_newer_remedy_replaces_the_older_one()
    {
        var manager = BuildManager();
        var instanceId = Guid.NewGuid();

        manager.MarkArtifactRejected(instanceId, "echo_mismatch");
        manager.MarkRequiresRestart(instanceId, "swap bracket");

        manager.GetRequiresRestart(instanceId).Should().Be("swap bracket");
        manager.GetArtifactRejected(instanceId).Should().BeNull(
            "the card would otherwise prescribe two different actions for one instance");
        manager.GetHostUpgradeRequired(instanceId).Should().BeNull();
    }
}
