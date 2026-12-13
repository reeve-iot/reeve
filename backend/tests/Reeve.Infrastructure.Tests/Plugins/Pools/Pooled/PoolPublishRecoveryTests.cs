using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PoolPublishRecoveryTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string SecondPool = "second";
    private const string OtherPool = "other";
    private const string InPlaceTypeId = "in-place-type";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly RecordingLog<PoolPublishRecovery> log = new();
    private readonly List<IAsyncDisposable> services = [];
    private PooledRig rig = null!;
    private PluginInstanceManager? manager;
    private CountingPublications? seen;

    public async ValueTask InitializeAsync()
    {
        rig = await PooledRig.StartAsync();
        HostServicesAre(PoolHostFakes.Create().Host);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var service in services)
        {
            await service.DisposeAsync();
        }

        if (manager is not null)
        {
            await manager.StopAllAsync(CancellationToken.None).WaitAsync(HangGuard);
        }

        await rig.DisposeAsync();
    }

    [Fact]
    public async Task An_instance_whose_start_met_no_pool_starts_at_the_publish_without_the_sweep_being_driven()
    {
        await StartMeetingNoPoolAsync();
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager!);
        await RecoveryAsync(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);

        var second = await rig.AddPoolAsync(SecondPool);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);
        await manager!.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be(SecondPool);
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().Equal(_instanceId);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        log.At(LogLevel.Information).Should().Equal("Pool second is published; starting its 1 waiting plugin instances.");
    }

    [Fact]
    public async Task An_instance_of_a_pool_another_replica_hosts_is_left_alone_until_a_session_of_the_pool_is_admitted_here()
    {
        InstallAndAssign();
        manager = NewManager(
            registryFactory: rig.Factory, registryTypeId: FixtureTypeId, pooledTypes: Types(), poolHostRule: ClusteredRuleOver(rig.Replicas, rig.Assignments));
        _records.MarkBootFinished();
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(0);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
        var observed = new ObservedStarts(manager);
        await RecoveryAsync(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);

        var second = await rig.AddPoolAsync(SecondPool);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().Equal(_instanceId);
    }

    [Fact]
    public async Task An_instance_backing_off_after_session_ended_is_not_requested_by_the_publish_and_keeps_its_back_off()
    {
        InstallAndAssign();
        manager = NewManager(pooledTypes: Types());
        var first = await rig.PreparePoolAsync(SecondPool);
        first.Calls.FailCalls(LifecycleTargets.Create, new PoolCallException(PoolCallCodes.SessionEnded, "The pool session ended."));
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager);
        await RecoveryAsync(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        rig.Publish(first);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(1);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty("two failures are recorded and the retry is not due");

        var second = await rig.AddPoolAsync(SecondPool);
        await observed.WhenCalledAsync(3).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        observed.Answers[2].Should().Be(0);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty("the publish left the back-off as it was");
    }

    [Fact]
    public async Task An_instance_whose_retry_after_session_ended_is_due_starts_at_the_publish()
    {
        InstallAndAssign();
        manager = NewManager(pooledTypes: Types());
        var first = await rig.PreparePoolAsync(SecondPool);
        first.Calls.FailCalls(LifecycleTargets.Create, new PoolCallException(PoolCallCodes.SessionEnded, "The pool session ended."));
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager);
        await RecoveryAsync(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        rig.Publish(first);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);
        observed.Answers[1].Should().Be(1, "the publication requested the start that failed");
        first.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal([_instanceId], "one failure is recorded and its retry is due");

        var second = await rig.AddPoolAsync(SecondPool);
        await observed.WhenCalledAsync(3).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        observed.Answers[2].Should().Be(1);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().Equal(_instanceId);
    }

    [Fact]
    public async Task A_publish_of_the_default_pool_starts_the_instance_that_runs_in_a_pool_and_leaves_the_in_place_one_to_the_sweep()
    {
        InstallPoolFixture();
        SetConfig();
        var inPlaceInstanceId = Guid.NewGuid();
        using (var db = NewDb())
        {
            db.PluginInstances.Add(new Reeve.Domain.Entities.PluginInstance(inPlaceInstanceId, InPlaceTypeId, "In place", true, DateTimeOffset.UtcNow));
            db.SaveChanges();
        }

        manager = NewManager(registryFactory: new InPlaceFactory(), pooledTypes: Types(), registryTypeId: InPlaceTypeId);
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager);
        await RecoveryAsync(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        observed.Answers.Should().Equal([1]);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        manager.IsInstanceRunning(inPlaceInstanceId).Should().BeFalse("the publish does not request an instance that runs in no pool");
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(1);
        await manager.SettledAsync(inPlaceInstanceId).WaitAsync(HangGuard);
        manager.IsInstanceRunning(inPlaceInstanceId).Should().BeTrue("the sweep still starts it");
    }

    [Fact]
    public async Task A_publish_in_safe_mode_starts_nothing()
    {
        await StartMeetingNoPoolAsync();
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager!);
        var recovery = await RecoveryAsync(observed, safeMode: true);

        var second = await rig.AddPoolAsync(SecondPool);
        await manager!.SettledAsync(_instanceId).WaitAsync(HangGuard);

        await recovery.ExecuteTask!.WaitAsync(HangGuard);
        observed.Answers.Should().BeEmpty();
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        log.Everything().Should().BeEmpty();
    }

    [Fact]
    public async Task A_publish_of_one_pool_starts_nothing_of_a_type_assigned_to_another()
    {
        await StartMeetingNoPoolAsync();
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager!);
        await RecoveryAsync(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);

        var other = await rig.AddPoolAsync(OtherPool);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);
        await manager!.SettledAsync(_instanceId).WaitAsync(HangGuard);

        observed.Answers.Should().Equal(0, 0);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        other.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        log.At(LogLevel.Information).Should().BeEmpty();
    }

    [Fact]
    public async Task A_publish_before_the_boot_finished_starts_its_waiting_instances_when_the_boot_finishes()
    {
        await StartMeetingNoPoolAsync();
        var observed = new ObservedStarts(manager!);
        await RecoveryAsync(observed);
        var second = await rig.AddPoolAsync(SecondPool);
        await PublicationsSeenAsync(2);
        await BootWaitersAsync(1);

        manager!.IsInstanceRunning(_instanceId).Should().BeFalse("the publication of the pool that connects from outside waits for the boot");
        observed.Answers.Should().BeEmpty();
        _records.MarkBootFinished();
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        observed.Answers.Sum().Should().Be(1);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be(SecondPool);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        log.At(LogLevel.Information).Should().Equal("Pool second is published; starting its 1 waiting plugin instances.");
    }

    [Fact]
    public async Task A_publish_before_a_boot_that_never_finishes_ends_with_the_stop_and_starts_nothing()
    {
        await StartMeetingNoPoolAsync();
        var observed = new ObservedStarts(manager!);
        var recovery = await RecoveryAsync(observed);
        var second = await rig.AddPoolAsync(SecondPool);
        await PublicationsSeenAsync(2);
        await BootWaitersAsync(1);

        await recovery.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        observed.Answers.Should().BeEmpty();
        manager!.IsInstanceRunning(_instanceId).Should().BeFalse();
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        log.Everything().Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_published_and_lost_again_before_the_boot_finished_starts_nothing_that_stays()
    {
        await StartMeetingNoPoolAsync();
        var observed = new ObservedStarts(manager!);
        await RecoveryAsync(observed);
        var second = await rig.AddPoolAsync(SecondPool);
        await PublicationsSeenAsync(2);
        await BootWaitersAsync(1);
        await second.LoseAsync();
        var waits = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);

        _records.MarkBootFinished();
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        await manager!.SettledAsync(_instanceId).WaitAsync(HangGuard);

        observed.Answers.Should().Equal(0);
        log.Everything().Should().BeEmpty("a publication whose replica is lost when the boot finishes starts nothing and writes no line");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PluginCallCodes.PoolNotRunning).And.Contain("is not connected");
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal([_instanceId], "the start that failed at once as not connected records no back-off");
        rig.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(waits, "the start fails at once as not connected");
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task A_publish_of_the_default_pool_before_the_boot_finished_starts_nothing_and_logs_nothing()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: Types());
        var observed = new ObservedStarts(manager);
        var recovery = await RecoveryAsync(observed);
        await rig.AddPoolAsync(OtherPool);
        await PublicationsSeenAsync(2);
        await BootWaitersAsync(1);

        _records.MarkBootFinished();
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        await recovery.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        observed.Entered.Should().Be(1, "only the publication of the pool that connects from outside started a recovery");
        observed.Answers.Should().Equal(0);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse("the default pool's publication inside the boot starts nothing");
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        log.Everything().Should().BeEmpty();
    }

    [Fact]
    public async Task A_publish_of_the_default_pool_that_connects_before_the_boot_finished_starts_its_waiting_instances_when_the_boot_finishes()
    {
        InstallPoolFixture();
        SetConfig();
        var none = TestPoolLaunches.None();
        manager = NewManager(pooledTypes: Types(none));
        var observed = new ObservedStarts(manager);
        await RecoveryAsync(observed, launches: none);
        await PublicationsSeenAsync(1);
        await BootWaitersAsync(1);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse("the publication of the default pool that connects waits for the boot");
        observed.Answers.Should().BeEmpty();
        _records.MarkBootFinished();
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        observed.Answers.Sum().Should().Be(1);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be(PoolIds.Default);
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        log.At(LogLevel.Information).Should().Equal("Pool default is published; starting its 1 waiting plugin instances.");
    }

    [Fact]
    public async Task A_default_pool_instance_whose_boot_pass_start_failed_is_started_by_the_first_sweep_not_at_the_boot_end()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: Types());
        rig.Calls.FailCalls(LifecycleTargets.Create, new PoolCallException(PoolCallCodes.SessionEnded, "The pool session ended."));
        (await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard)).Should().NotBeOfType<CallResult.Ok>();
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        var observed = new ObservedStarts(manager);
        var recovery = await RecoveryAsync(observed);
        await rig.AddPoolAsync(OtherPool);
        await PublicationsSeenAsync(2);
        await BootWaitersAsync(1);

        _records.MarkBootFinished();
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        await recovery.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        observed.Entered.Should().Be(1, "only the publication of the pool that connects from outside started a recovery");
        observed.Answers.Should().Equal(0);
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(1, "the boot end did not retry the failed start");
        log.Everything().Should().BeEmpty();
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(1);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(2, "the first sweep started it");
    }

    [Fact]
    public async Task Interleaving_a_publish_while_the_loss_recovery_restart_is_in_flight_joins_it_and_starts_the_instance_once()
    {
        var first = await rig.AddPoolAsync(SecondPool);
        InstallAndAssign();
        manager = NewManager(pooledTypes: Types());
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager);
        var lossSees = new CountingPublications(rig.Publications);
        var restartRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarting = Substitute.For<IPluginInstanceManager>();
        restarting.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var restart = manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
            restartRequested.TrySetResult();
            return restart;
        });
        var loss = new PoolLossRecovery(lossSees, rig.Bindings, restarting, Substitute.For<IExternalPoolSessions>(), Substitute.For<IPoolLossOutage>(), new RecordingLog<PoolLossRecovery>());
        services.Add(new Stopping(loss));
        await loss.StartAsync(CancellationToken.None);
        await RecoveryAsync(observed);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);
        await lossSees.WhenSeenAsync(2).WaitAsync(HangGuard);
        var second = await rig.PreparePoolAsync(SecondPool);
        var read = rig.Assignments.HoldNextRead(FixtureTypeId, async () =>
        {
            await first.LoseAsync();
            return true;
        });
        read.Arm();
        var losing = read.Start();
        await read.Reached.WaitAsync(HangGuard);
        await restartRequested.Task.WaitAsync(HangGuard);
        rig.Publish(second);
        await observed.WhenCalledAsync(3).WaitAsync(HangGuard);

        observed.Answers[2].Should().Be(0, "the restart's start is in flight and the publish joins it");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse("the restart's start has not reached its pool");
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        read.Release();
        await losing.WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue("one running copy");
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        first.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
    }

    [Fact]
    public async Task Interleaving_a_publish_while_a_sweeps_start_is_in_flight_joins_it_and_starts_the_instance_once()
    {
        InstallAndAssign();
        manager = NewManager(pooledTypes: Types());
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager);
        await RecoveryAsync(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        var second = await rig.PreparePoolAsync(SecondPool);
        var read = rig.Assignments.HoldNextRead(FixtureTypeId, () => manager.RecoverEnabledInstancesAsync(CancellationToken.None));
        read.Arm();
        var sweeping = read.Start();
        await read.Reached.WaitAsync(HangGuard);

        rig.Publish(second);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);

        observed.Answers[1].Should().Be(0, "the sweep's start is in flight and the publish joins it");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse("the sweep's start has not reached its pool");
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        read.Release();
        (await sweeping.WaitAsync(HangGuard)).Should().Be(1);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
    }

    [Fact]
    public async Task Interleaving_a_publish_after_an_outside_pool_start_looked_for_its_replica_joins_the_start_that_then_fails_and_the_next_sweep_starts_the_instance()
    {
        InstallAndAssign();
        var look = new HoldingLook(rig.Replicas);
        manager = NewManager(pooledTypes: PooledFactories.TypesOver(
            look, new PoolCalls(() => look, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: rig.Verifications));
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager);
        await RecoveryAsync(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        var second = await rig.PreparePoolAsync(SecondPool);
        var held = look.HoldNext(SecondPool, () => manager.RecoverEnabledInstancesAsync(CancellationToken.None));
        held.Arm();
        var sweeping = held.Start();
        await held.Reached.WaitAsync(HangGuard);

        rig.Publish(second);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);

        observed.Answers[1].Should().Be(0, "the sweep's start is in flight and the publish joins it");
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        held.Release();
        (await sweeping.WaitAsync(HangGuard)).Should().Be(1);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse("the start looked before the publication and failed");
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PluginCallCodes.PoolNotRunning).And.Contain("is not connected");
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(1);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue("the next sweep starts it");
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
    }

    [Fact]
    public async Task Interleaving_two_publishes_whose_recoveries_overlap_start_the_instance_once()
    {
        InstallAndAssign();
        manager = NewManager(pooledTypes: Types());
        _records.MarkBootFinished();
        var gated = new GatedStarts(new ObservedStarts(manager));
        await RecoveryAsync(gated);
        await gated.WhenReturnedAsync(1).WaitAsync(HangGuard);
        gated.Arm();

        var firstPool = await rig.AddPoolAsync(SecondPool);
        var secondPool = await rig.AddPoolAsync(SecondPool);
        await gated.WhenEnteredAsync(3).WaitAsync(HangGuard);
        gated.Release();
        await gated.WhenReturnedAsync(3).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        gated.Answers.Skip(1).Sum().Should().Be(1, "one of the two recoveries requested the start and the other joined it");
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        (firstPool.Calls.CountOf(LifecycleTargets.Create) + secondPool.Calls.CountOf(LifecycleTargets.Create)).Should().Be(1);
        log.At(LogLevel.Information).Should().Equal("Pool second is published; starting its 1 waiting plugin instances.");
    }

    [Fact]
    public async Task A_recovery_that_fails_is_logged_after_the_publish_returned_and_ends_nothing()
    {
        using var replicas = new ControllableReplicas();
        var starts = Substitute.For<IWaitingInstanceStarts>();
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var publishReturned = new ManualResetEventSlim();
        var secondCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        starts.RecoverInstancesAsync(Arg.Any<Func<string, bool>>(), Arg.Any<CancellationToken>()).Returns(
            _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    entered.TrySetResult();
                    publishReturned.Wait(HangGuard).Should().BeTrue("the publish returns while the first recovery has not left its first call");
                    return failure.Task;
                }

                secondCall.TrySetResult();
                return Task.FromResult(0);
            });
        var recovery = new PoolPublishRecovery(replicas, starts, Substitute.For<IPoolAssignments>(), new SafeModeState(false, null), _records, TestPoolLaunches.Child(), log);
        services.Add(new Stopping(recovery));
        await recovery.StartAsync(CancellationToken.None);

        await Task.Run(() => replicas.PublishIn(SecondPool)).WaitAsync(HangGuard);
        publishReturned.Set();
        await entered.Task.WaitAsync(HangGuard);
        log.At(LogLevel.Error).Should().BeEmpty("the recovery is still pending after the publish returned");
        failure.SetException(new InvalidOperationException("the recovery failed"));
        await log.WhenLoggedAsync(LogLevel.Error).WaitAsync(HangGuard);
        replicas.PublishIn(OtherPool);
        await secondCall.Task.WaitAsync(HangGuard);

        log.At(LogLevel.Error).Should().ContainSingle();
    }

    private Task PublicationsSeenAsync(int count) => seen!.WhenSeenAsync(count).WaitAsync(HangGuard);

    private Task BootWaitersAsync(int count) =>
        Spin.UntilAsync(() => _records.BootWaiters >= count, because: "the recoveries never reached the boot wait");

    private async Task StartMeetingNoPoolAsync()
    {
        InstallAndAssign();
        manager = NewManager(pooledTypes: Types());
        var waits = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);
        var start = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        (await start.WaitAsync(HangGuard)).Should().NotBeOfType<CallResult.Ok>();
        rig.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(waits, "a start for a pool that connects from outside does not wait");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    private static PoolHostRule ClusteredRuleOver(IPoolReplicas replicas, IPoolAssignments assignments)
    {
        var coordination = Substitute.For<Reeve.Infrastructure.Cluster.IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(true);
        return new PoolHostRule(coordination, TestPoolLaunches.Child(), replicas, assignments);
    }

    private void InstallAndAssign()
    {
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
    }

    private async Task<PoolPublishRecovery> RecoveryAsync(IWaitingInstanceStarts starts, bool safeMode = false, PoolLaunches? launches = null)
    {
        seen = new CountingPublications(rig.Publications);
        var recovery = new PoolPublishRecovery(seen, starts, rig.Assignments, new SafeModeState(safeMode, safeMode ? "test" : null), _records, launches ?? TestPoolLaunches.Child(), log);
        services.Add(new Stopping(recovery));
        await recovery.StartAsync(CancellationToken.None);
        return recovery;
    }

    private string? PoolOfRunning() => ((PooledPlugin)manager!.GetLoadedPlugin(_instanceId)!).PoolId;

    private PooledPluginTypes Types(PoolLaunches? launches = null) =>
        PooledFactories.TypesOver(
            rig.Replicas, new PoolCalls(() => rig.Replicas, launches ?? TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: rig.Verifications);

    private sealed class Stopping(Microsoft.Extensions.Hosting.BackgroundService service) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await service.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
            service.Dispose();
        }
    }

    private sealed class HoldingLook(IPoolReplicas inner) : IPoolReplicas
    {
        private readonly Lock gate = new();
        private (string PoolId, FixedPoolAssignments.ReadHold Hold)? held;

        public FixedPoolAssignments.ReadHold<T> HoldNext<T>(string poolId, Func<Task<T>> party) =>
            new(party, hold =>
            {
                lock (gate)
                {
                    held = (poolId, hold);
                }
            });

        public PoolReplica? TryGetLocal(string poolId)
        {
            var found = inner.TryGetLocal(poolId);
            FixedPoolAssignments.ReadHold? hold = null;
            lock (gate)
            {
                if (held is { } current && current.PoolId == poolId)
                {
                    held = null;
                    hold = current.Hold;
                }
            }

            hold?.Pass();
            return found;
        }

        public PoolReplica? Find(PoolReplicaId replicaId) => inner.Find(replicaId);

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) =>
            inner.WaitForLocalAsync(poolId, cancellationToken);

        public void Abandon(PoolReplicaId replicaId, string reason) => inner.Abandon(replicaId, reason);
    }

    private sealed class ObservedStarts(IWaitingInstanceStarts inner) : IWaitingInstanceStarts
    {
        private readonly Lock gate = new();
        private readonly List<int> answers = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
        private int entered;

        public int Entered => Volatile.Read(ref entered);

        public IReadOnlyList<int> Answers
        {
            get
            {
                lock (gate)
                {
                    return [.. answers];
                }
            }
        }

        public Task WhenCalledAsync(int count)
        {
            lock (gate)
            {
                if (answers.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, signal));
                return signal.Task;
            }
        }

        public async Task<int> RecoverInstancesAsync(Func<string, bool> ofPluginType, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref entered);
            var requested = await inner.RecoverInstancesAsync(ofPluginType, cancellationToken);
            lock (gate)
            {
                answers.Add(requested);
                foreach (var (count, signal) in waiting.Where(entry => answers.Count >= entry.Count))
                {
                    signal.TrySetResult();
                }
            }

            return requested;
        }
    }

    private sealed class GatedStarts(IWaitingInstanceStarts inner) : IWaitingInstanceStarts
    {
        private readonly Lock gate = new();
        private readonly List<int> answers = [];
        private readonly List<(int Count, bool Returned, TaskCompletionSource Signal)> waiting = [];
        private int entered;
        private int returned;
        private TaskCompletionSource? hold;

        public IReadOnlyList<int> Answers
        {
            get
            {
                lock (gate)
                {
                    return [.. answers];
                }
            }
        }

        public void Arm()
        {
            lock (gate)
            {
                hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Release()
        {
            lock (gate)
            {
                hold!.TrySetResult();
            }
        }

        public Task WhenEnteredAsync(int count) => WhenAsync(count, returnedCalls: false);

        public Task WhenReturnedAsync(int count) => WhenAsync(count, returnedCalls: true);

        public async Task<int> RecoverInstancesAsync(Func<string, bool> ofPluginType, CancellationToken cancellationToken)
        {
            TaskCompletionSource? armed;
            lock (gate)
            {
                entered++;
                Signal();
                armed = hold;
            }

            if (armed is not null)
            {
                await armed.Task.ConfigureAwait(false);
            }

            var requested = await inner.RecoverInstancesAsync(ofPluginType, cancellationToken);
            lock (gate)
            {
                answers.Add(requested);
                returned++;
                Signal();
            }

            return requested;
        }

        private Task WhenAsync(int count, bool returnedCalls)
        {
            lock (gate)
            {
                if ((returnedCalls ? returned : entered) >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, returnedCalls, signal));
                return signal.Task;
            }
        }

        private void Signal()
        {
            foreach (var entry in waiting.Where(entry => (entry.Returned ? returned : entered) >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }
    }

    private sealed class InPlaceFactory : IPluginFactory
    {
        public string PluginTypeId => InPlaceTypeId;

        public string DisplayName => "In place";

        public string Description => "A factory a host registered itself.";

        public PluginCategory Category => PluginCategory.Input;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) => new InPlacePlugin();
    }

    private sealed class InPlacePlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
