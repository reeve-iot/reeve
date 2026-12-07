using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PoolPublishRecoveryTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string SecondPool = "second";
    private const string OtherPool = "other";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly RecordingLog<PoolPublishRecovery> log = new();
    private readonly List<IAsyncDisposable> services = [];
    private PooledRig rig = null!;
    private PluginInstanceManager? manager;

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
        Recovery(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);

        var second = await rig.AddPoolAsync(SecondPool);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);
        await manager!.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        PoolOfRunning().Should().Be(SecondPool);
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().Equal(_instanceId);
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        log.At(LogLevel.Information).Should().ContainSingle().Which.Should().Contain(SecondPool).And.Contain("1");
    }

    [Fact]
    public async Task An_instance_backing_off_after_session_ended_starts_at_the_publish()
    {
        InstallAndAssign();
        manager = NewManager(pooledTypes: Types());
        var observed = new ObservedStarts(manager);
        Recovery(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);
        var first = await rig.AddPoolAsync(SecondPool);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);
        first.Calls.FailCalls(LifecycleTargets.Create, new PoolCallException(PoolCallCodes.SessionEnded, "The pool session ended."));
        (await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard)).Should().BeOfType<CallResult.Failed>();
        _records.MarkBootFinished();
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(1);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty("two failures are recorded and the retry is not due");

        var second = await rig.AddPoolAsync(SecondPool);
        await observed.WhenCalledAsync(3).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().Equal(_instanceId);
    }

    [Fact]
    public async Task A_publish_of_one_pool_starts_nothing_of_a_type_assigned_to_another()
    {
        await StartMeetingNoPoolAsync();
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager!);
        Recovery(observed);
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
    public async Task A_publish_before_the_boot_finished_starts_nothing()
    {
        await StartMeetingNoPoolAsync();
        var observed = new ObservedStarts(manager!);
        Recovery(observed);
        await observed.WhenCalledAsync(1).WaitAsync(HangGuard);

        var second = await rig.AddPoolAsync(SecondPool);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);
        await manager!.SettledAsync(_instanceId).WaitAsync(HangGuard);

        observed.Answers.Should().Equal(0, 0);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task Interleaving_a_publish_while_loss_recovery_restarts_the_same_instance_starts_it_once()
    {
        var first = await rig.AddPoolAsync(SecondPool);
        InstallAndAssign();
        manager = NewManager(pooledTypes: Types());
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        _records.MarkBootFinished();
        var observed = new ObservedStarts(manager);
        var lossSees = new CountingPublications(rig.Publications);
        var lossLog = new RecordingLog<PoolLossRecovery>();
        var restartRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarting = Substitute.For<IPluginInstanceManager>();
        restarting.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var restart = manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
            restartRequested.TrySetResult();
            return restart;
        });
        var loss = new PoolLossRecovery(lossSees, rig.Bindings, restarting, lossLog);
        services.Add(new Stopping(loss));
        await loss.StartAsync(CancellationToken.None);
        Recovery(observed);
        await observed.WhenCalledAsync(2).WaitAsync(HangGuard);
        await lossSees.WhenSeenAsync(2).WaitAsync(HangGuard);

        await first.LoseAsync();
        var second = await rig.AddPoolAsync(SecondPool);
        await restartRequested.Task.WaitAsync(HangGuard);
        await observed.WhenCalledAsync(3).WaitAsync(HangGuard);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue("one running copy");
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(1, "the restart and the start the publish requested made one start between them");
        first.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
    }

    [Fact]
    public async Task An_observer_that_throws_is_logged_and_the_publish_returns()
    {
        var replicas = new ControllableReplicas();
        var starts = Substitute.For<IWaitingInstanceStarts>();
        var calls = 0;
        var secondCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        starts.RecoverInstancesAsync(Arg.Any<Func<string, bool>>(), Arg.Any<CancellationToken>()).Returns(
            _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return Task.FromException<int>(new InvalidOperationException("the recovery failed"));
                }

                secondCall.TrySetResult();
                return Task.FromResult(0);
            });
        var recovery = new PoolPublishRecovery(replicas, starts, Substitute.For<IPoolAssignments>(), log);
        services.Add(new Stopping(recovery));
        await recovery.StartAsync(CancellationToken.None);

        replicas.PublishIn(SecondPool);
        await log.WhenLoggedAsync(LogLevel.Error).WaitAsync(HangGuard);
        replicas.PublishIn(OtherPool);
        await secondCall.Task.WaitAsync(HangGuard);

        log.At(LogLevel.Error).Should().ContainSingle();
        replicas.Dispose();
    }

    private async Task StartMeetingNoPoolAsync()
    {
        InstallAndAssign();
        manager = NewManager(pooledTypes: Types());
        var waits = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);
        var start = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        await rig.Time.WaitForTimerAsync(PooledPlugin.PoolComesUp, waits + 1).WaitAsync(HangGuard);
        rig.Time.Advance(PooledPlugin.PoolComesUp);
        (await start.WaitAsync(HangGuard)).Should().NotBeOfType<CallResult.Ok>();
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    private void InstallAndAssign()
    {
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, SecondPool);
    }

    private PoolPublishRecovery Recovery(IWaitingInstanceStarts starts)
    {
        var recovery = new PoolPublishRecovery(rig.Publications, starts, rig.Assignments, log);
        services.Add(new Stopping(recovery));
        recovery.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        return recovery;
    }

    private string? PoolOfRunning() => ((PooledPlugin)manager!.GetLoadedPlugin(_instanceId)!).PoolId;

    private PooledPluginTypes Types() =>
        PooledFactories.TypesOver(
            rig.Replicas, new PoolCalls(() => rig.Replicas), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: rig.Verifications);

    private sealed class Stopping(Microsoft.Extensions.Hosting.BackgroundService service) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    private sealed class CountingPublications(IPoolPublications inner) : IPoolPublications
    {
        private readonly Lock gate = new();
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
        private int seen;

        public IReadOnlyList<PoolReplica> Published => inner.Published;

        public IDisposable Observe(Action<PoolReplica> published) => inner.Observe(replica =>
        {
            published(replica);
            lock (gate)
            {
                seen++;
                foreach (var (count, signal) in waiting.Where(entry => seen >= entry.Count))
                {
                    signal.TrySetResult();
                }
            }
        });

        public Task WhenSeenAsync(int count)
        {
            lock (gate)
            {
                if (seen >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, signal));
                return signal.Task;
            }
        }
    }

    private sealed class ObservedStarts(IWaitingInstanceStarts inner) : IWaitingInstanceStarts
    {
        private readonly Lock gate = new();
        private readonly List<int> answers = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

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
}
