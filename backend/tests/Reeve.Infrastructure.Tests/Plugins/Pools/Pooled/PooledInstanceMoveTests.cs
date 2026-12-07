using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledInstanceMoveTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string SecondPool = "second";
    private const string ThirdPool = "third";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    private readonly RecordingLog<PluginPoolAssignmentConvergence> log = new();
    private readonly Reeve.Infrastructure.Tests.Plugins.Cluster.TimerLog convergenceTime = new();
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
    public async Task An_instance_in_default_whose_type_is_assigned_to_the_second_pool_is_reloaded_and_binds_there_and_the_walk_is_settled_afterwards()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        Running.Misplaced().Should().ContainSingle().Which.Should().Be(new MisplacedInstance(_instanceId, FixtureTypeId, PoolIds.Default, SecondPool));

        await Convergence().RunAsync(CancellationToken.None).WaitAsync(HangGuard);

        PoolOfRunning().Should().Be(SecondPool);
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().Equal(_instanceId);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().BeEmpty();
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(1);
        Running.Misplaced().Should().BeEmpty();
        log.At(LogLevel.Information).Should().ContainSingle().Which
            .Should().Contain(FixtureTypeId).And.Contain(_instanceId.ToString()).And.Contain("'default'").And.Contain("'second'");
        log.At(LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_whose_type_the_second_pool_refuses_keeps_running_in_default_and_the_walk_stays_unsettled_with_the_refusal_reported_once()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        rig.Verifications.RefuseIn(SecondPool, PooledCallFailures.Verification(PluginCallCodes.DeclarationMismatch, "The plugin does not match its manifest."));
        using var superseded = new CancellationTokenSource();

        var run = Convergence().RunAsync(superseded.Token);
        await convergenceTime.TimerWithDue(RetryDelay).WaitAsync(HangGuard);

        run.IsCompleted.Should().BeFalse("the walk left the instance misplaced");
        manager!.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be(PoolIds.Default);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().Equal(_instanceId);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(0, "a refusal keeps the old copy");
        rig.Verifications.VerifiedPools.Count(pool => pool == SecondPool).Should().Be(1, "the refusal is reached once and the reload does not go on");
        log.At(LogLevel.Warning).Should().ContainSingle().Which
            .Should().Contain(FixtureTypeId).And.Contain(_instanceId.ToString()).And.Contain("'default'").And.Contain("'second'");
        Running.Misplaced().Should().ContainSingle();
        await superseded.CancelAsync();
        await run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task An_instance_whose_assigned_pool_has_no_replica_stops_meets_no_pool_counts_no_failure_and_is_started_there_by_the_recovery_sweep_once_the_pool_is_published()
    {
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        var waits = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);

        var run = Convergence().RunAsync(CancellationToken.None);
        await rig.Time.WaitForTimerAsync(PooledPlugin.PoolComesUp, waits + 1).WaitAsync(HangGuard);
        rig.Time.Advance(PooledPlugin.PoolComesUp);
        await rig.Time.WaitForTimerAsync(PooledPlugin.PoolComesUp, waits + 2).WaitAsync(HangGuard);
        rig.Time.Advance(PooledPlugin.PoolComesUp);
        await run.WaitAsync(HangGuard);

        manager!.IsInstanceRunning(_instanceId).Should().BeFalse("the old copy was stopped and the start met no pool");
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PluginCallCodes.PoolNotRunning).And.Contain("the pool 'ghost'");
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal([_instanceId], "a start that met no pool counts no failure towards the back-off");
        var ghost = await rig.AddPoolAsync("ghost");
        _records.MarkBootFinished();
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(1);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be("ghost");
        rig.Bindings.InstancesBoundTo(ghost.ReplicaId).Should().Equal(_instanceId);
    }

    [Fact]
    public async Task A_start_that_published_before_the_assignment_moved_is_moved_by_the_walk()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, SecondPool);

        await Convergence().RunAsync(CancellationToken.None).WaitAsync(HangGuard);

        PoolOfRunning().Should().Be(SecondPool);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
    }

    [Fact]
    public async Task Interleaving_a_start_that_bound_in_default_and_publishes_after_the_assignment_moved_requests_the_move_itself_and_the_instance_ends_in_the_second_pool()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: Types());
        var hold = rig.Calls.HoldCalls(LifecycleTargets.Start);
        var start = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        await rig.Calls.WaitForCallAsync(LifecycleTargets.Start);
        rig.Assignments.Assign(FixtureTypeId, SecondPool);

        hold.Release();
        RequireOk(await start.WaitAsync(HangGuard));
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        PoolOfRunning().Should().Be(SecondPool);
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().Equal(_instanceId);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().BeEmpty();
    }

    [Fact]
    public async Task Interleaving_a_start_that_published_before_the_walk_while_its_own_check_is_pending_is_moved_once_by_whichever_requests_first()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: Types());
        var startHold = rig.Calls.HoldCalls(LifecycleTargets.Start);
        var start = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        await rig.Calls.WaitForCallAsync(LifecycleTargets.Start);
        var checkHold = rig.Assignments.HoldNextRead(FixtureTypeId);
        startHold.Release();
        await checkHold.Reached;
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        Running.Misplaced().Should().ContainSingle("the start published and its own check has not read the assignment yet");

        var walk = Convergence().RunAsync(CancellationToken.None);
        checkHold.Release();
        RequireOk(await start.WaitAsync(HangGuard));
        await walk.WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        PoolOfRunning().Should().Be(SecondPool);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1, "one move, whichever request came first");
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(1);
        Running.Misplaced().Should().BeEmpty();
    }

    [Fact]
    public async Task Interleaving_two_walks_of_two_generations_with_the_first_superseded_leaves_the_instance_in_the_pool_of_the_last_assignment()
    {
        var second = await rig.AddPoolAsync(SecondPool);
        var third = await rig.AddPoolAsync(ThirdPool);
        await StartRunningAsync();
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
        var judging = rig.Verifications.HoldNextVerificationIn(SecondPool);
        using var firstSuperseded = new CancellationTokenSource();
        var first = Convergence().RunAsync(firstSuperseded.Token);
        await judging.Reached;

        rig.Assignments.Assign(FixtureTypeId, ThirdPool);
        await firstSuperseded.CancelAsync();
        await first.WaitAsync(HangGuard);
        var secondRun = Convergence().RunAsync(CancellationToken.None);
        judging.Release();
        await secondRun.WaitAsync(HangGuard);
        await manager!.SettledAsync(_instanceId).WaitAsync(HangGuard);

        PoolOfRunning().Should().Be(ThirdPool);
        rig.Bindings.InstancesBoundTo(third.ReplicaId).Should().Equal(_instanceId);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0, "the instance never bound in the pool of the superseded assignment");
        third.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        Running.Misplaced().Should().BeEmpty();
    }

    private IRunningPluginPools Running => manager!;

    private string? PoolOfRunning() => ((PooledPlugin)manager!.GetLoadedPlugin(_instanceId)!).PoolId;

    private async Task StartRunningAsync()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: Types());
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be(PoolIds.Default);
    }

    private PooledPluginTypes Types() =>
        PooledFactories.TypesOver(
            rig.Replicas, new PoolCalls(() => rig.Replicas), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: rig.Verifications);

    private PluginPoolAssignmentConvergence Convergence()
    {
        _records.MarkBootFinished();
        return new(new NoMisplacedScopes(), manager!, _records, new SafeModeState(false, null), Options.Create(new PluginsOptions()), convergenceTime, log, _lifetime);
    }

    private sealed class NoMisplacedScopes : IMisplacedScopes
    {
        public Task<int> EndMisplacedAsync(CancellationToken cancellationToken) => Task.FromResult(0);
    }
}
