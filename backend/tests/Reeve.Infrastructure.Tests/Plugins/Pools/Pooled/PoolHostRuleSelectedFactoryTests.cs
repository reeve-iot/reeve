using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PoolHostRuleSelectedFactoryTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string SecondPool = "second";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FixedPoolHostRule rule = FixedPoolHostRule.Never();
    private PooledRig rig = null!;
    private PluginInstanceManager? manager;

    public async ValueTask InitializeAsync()
    {
        rig = await PooledRig.StartAsync();
        HostServicesAre(PoolHostFakes.Create().Host);
    }

    public async ValueTask DisposeAsync()
    {
        if (manager is not null)
        {
            await manager.StopAllAsync(CancellationToken.None).WaitAsync(HangGuard);
        }

        await rig.DisposeAsync();
    }

    [Fact]
    public async Task A_start_skips_a_pooled_type_selected_at_the_installed_path_although_the_registry_holds_no_factory_for_it()
    {
        InstallPoolFixture();
        SetConfig();
        rule.HostedElsewhere(PoolIds.Default);
        manager = NewManager(poolHostRule: rule, pooledTypes: Types());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.NotPoolHost));
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task A_sweep_selects_an_instance_whose_type_the_registry_does_not_hold_although_the_rule_holds_for_its_pool()
    {
        InstallPoolFixture();
        SetConfig();
        rule.HostedElsewhere(PoolIds.Default);
        manager = NewManager(poolHostRule: rule, pooledTypes: Types());
        _records.MarkBootFinished();

        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal(_instanceId);
    }

    [Fact]
    public async Task A_reload_into_a_pool_the_rule_holds_for_skips_the_proxy_judgement_and_does_not_refuse()
    {
        await using var parts = await Egress.PooledEgressParts.StartAsync(
            grantStore: new Egress.FixedGrantStore([Reeve.PluginAbstractions.PluginPermissions.HttpOutbound]), scopes: InstallRecordScopes());
        await rig.AddPoolAsync(SecondPool);
        InstallPoolFixture([Reeve.PluginAbstractions.PluginPermissions.HttpOutbound]);
        SetConfig();
        manager = NewManager(registryFactory: rig.Factory, registryTypeId: FixtureTypeId, poolHostRule: rule, pooledTypes: Types(parts.Access));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        rule.HostedElsewhere(SecondPool);

        var (_, completion) = manager.RequestReloadForPool(_instanceId, SecondPool);
        var outcome = await completion.WaitAsync(HangGuard);

        outcome.Result.Should().NotBeOfType<CallResult.Failed>();
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    private PooledPluginTypes Types(Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressAccess? egress = null) =>
        PooledFactories.TypesOver(
            rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: rig.Verifications, offers: rig.Offers,
            egress: egress);
}
