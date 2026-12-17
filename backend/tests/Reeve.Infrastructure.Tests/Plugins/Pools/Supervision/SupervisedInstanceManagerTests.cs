using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class SupervisedInstanceManagerTests
{
    private const string Type = "fixture.plugin";

    private readonly Guid owned = Guid.NewGuid();
    private readonly Guid foreign = Guid.NewGuid();
    private readonly IPooledInstances pooled = Substitute.For<IPooledInstances>();
    private readonly PluginInstanceManager manager;

    public SupervisedInstanceManagerTests()
    {
        pooled.Owns(owned).Returns(true);
        manager = new PluginInstanceManager(
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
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
            Substitute.For<IPluginInstanceRowStore>(),
            TimeProvider.System,
            new Reeve.Infrastructure.Cluster.ReplicaEligibility(),
            Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance,
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            poolHostRule: Reeve.Tests.Shared.FixedPoolHostRule.Never(),
            assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions()), Substitute.For<IServiceScopeFactory>(), Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance),
            pooledTypes: Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(),
            assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance),
            remotePlugins: Reeve.Tests.Shared.NoRemotePlugins.Lookup,
            pooledInstances: pooled);
    }

    [Fact]
    public async Task A_start_of_an_instance_its_pool_supervisor_runs_asks_for_an_ensure_and_loads_nothing_in_process()
    {
        var result = await manager.StartInstanceWithResultAsync(owned, CancellationToken.None);

        result.Should().BeOfType<CallResult.Ok>();
        pooled.Received().Ensure();
        manager.IsInstanceRunning(owned).Should().BeFalse("only the pool's observation says it runs");
        ((IPluginFaultSnapshot)manager).StandingFaults().Should().BeEmpty();
    }

    [Fact]
    public async Task A_reload_a_restart_and_a_stop_of_a_supervised_instance_leave_the_work_to_the_supervisor()
    {
        var reload = await manager.ReloadPluginInstanceWithResultAsync(owned, CancellationToken.None);
        var restart = await manager.RestartInstanceWithResultAsync(owned, CancellationToken.None);
        var stop = await manager.StopInstanceWithResultAsync(owned, CancellationToken.None);

        reload.Should().BeOfType<CallResult.Ok>();
        restart.Should().BeOfType<CallResult.Ok>();
        stop.Should().BeOfType<CallResult.Stopped>();
        pooled.Received(3).Ensure();
    }

    [Fact]
    public void The_recovery_sweep_never_selects_an_instance_the_supervisor_owns()
    {
        var selected = manager.SelectInstancesNeedingRecovery([(owned, Type), (foreign, Type)]);

        selected.Should().Equal(foreign);
    }

    [Fact]
    public void An_instance_is_running_when_its_pool_observation_says_so_and_its_health_is_the_observed_one()
    {
        pooled.IsRunning(owned).Returns(true);
        var observed = new PluginHealthReport(PluginHealthStatus.Degraded, "slow", DateTimeOffset.UnixEpoch);
        pooled.HealthOf(owned).Returns(observed);

        manager.IsInstanceRunning(owned).Should().BeTrue();
        manager.GetHealth(owned).Should().Be(observed);
    }

    [Fact]
    public void A_replica_that_reset_its_recovery_back_offs_after_a_grant_change_resets_the_pool_back_offs_too()
    {
        ((IRunningPluginGrants)manager).ResetRecoveryBackoffs();

        pooled.Received(1).ResetBackoffs();
    }

    [Fact]
    public void The_pools_running_instances_are_listed_with_their_pool_beside_the_in_process_ones()
    {
        pooled.Running().Returns([(owned, Type, "pool-a")]);

        ((IRunningPluginPools)manager).RunningPools().Should().ContainKey(owned).WhoseValue.Should().Be("pool-a");
    }
}
