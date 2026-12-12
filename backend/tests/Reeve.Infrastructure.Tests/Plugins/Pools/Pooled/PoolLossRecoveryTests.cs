using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PoolLossRecoveryTests : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private const string ExtraPool = "extra";

    private readonly ControllableReplicas replicas = new();
    private readonly PooledBindings instances = new();
    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
    private readonly IExternalPoolSessions sessions = Substitute.For<IExternalPoolSessions>();
    private readonly IPoolLossOutage lossOutage = Substitute.For<IPoolLossOutage>();
    private readonly List<Guid> restarted = [];
    private readonly object gate = new();
    private readonly List<PoolLossRecovery> services = [];
    private TaskCompletionSource<int> restartCount = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int expected;

    public PoolLossRecoveryTests() =>
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => Record(call.Arg<Guid>()));

    [Fact]
    public async Task Every_instance_bound_to_the_lost_replica_is_restarted()
    {
        var replica = replicas.Publish();
        var bound = Bind(replica, 3);
        var recovery = await StartedAsync();
        Expect(3);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await restartCount.Task.WaitAsync(HangGuard);

        RestartedIds().Should().BeEquivalentTo(bound);
        await recovery.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_bindings_of_a_lost_replica_are_unbound_when_the_loss_is_observed_not_when_the_restart_runs()
    {
        var cleanup = new RecordingCleanup();
        var bindings = new PooledBindings([cleanup], NullLogger<PooledBindings>.Instance);
        var replica = replicas.Publish();
        var host = Substitute.For<IPluginHostServices>();
        var lost = Enumerable.Range(0, 3).Select(_ => new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), replica.ReplicaId, host)).ToList();
        var elsewhere = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), PoolReplicaId.New(), host);
        foreach (var binding in lost.Append(elsewhere))
        {
            bindings.Bind(binding);
        }

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await release.Task;
                return await Record(call.Arg<Guid>());
            });
        Expect(3);
        var recovery = new PoolLossRecovery(replicas, bindings, manager, sessions, lossOutage, NullLogger<PoolLossRecovery>.Instance);
        services.Add(recovery);
        await recovery.StartAsync(CancellationToken.None);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await cleanup.WhenCalledAsync(3, HangGuard);

        RestartedIds().Should().BeEmpty();
        cleanup.Calls.Should().BeEquivalentTo(lost);
        bindings.FindInstance(elsewhere.SubjectId, elsewhere.ReplicaId).Should().BeSameAs(elsewhere);
        release.SetResult();
        await restartCount.Task.WaitAsync(HangGuard);
        RestartedIds().Should().BeEquivalentTo(lost.Select(binding => binding.SubjectId));
        cleanup.Calls.Should().HaveCount(3);
    }

    [Fact]
    public async Task Unbinding_a_replica_ends_type_bindings_and_restarts_only_instances()
    {
        var replica = replicas.Publish();
        var host = Substitute.For<IPluginHostServices>();
        var instance = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), replica.ReplicaId, host);
        var types = Enumerable.Range(0, 2).Select(_ => new PooledBinding(PooledBindingKind.Type, "fixture.plugin", Guid.NewGuid(), replica.ReplicaId, host)).ToList();
        instances.Bind(instance);
        foreach (var type in types)
        {
            instances.Bind(type);
        }

        var recovery = await StartedAsync();
        Expect(1);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await restartCount.Task.WaitAsync(HangGuard);
        await recovery.StopAsync(CancellationToken.None);

        RestartedIds().Should().Equal(instance.SubjectId);
        instance.Ended.IsCancellationRequested.Should().BeTrue();
        types.Should().OnlyContain(type => type.Ended.IsCancellationRequested);
        instances.Find(types[0].BindingId, replica.ReplicaId).Should().BeNull();
    }

    [Fact]
    public async Task Instances_bound_to_no_replica_are_left_alone()
    {
        var replica = replicas.Publish();
        var bound = Bind(replica, 1);
        var elsewhere = Bind(PoolReplicaId.New(), 2);
        var recovery = await StartedAsync();
        Expect(1);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await restartCount.Task.WaitAsync(HangGuard);
        await recovery.StopAsync(CancellationToken.None);

        RestartedIds().Should().BeEquivalentTo(bound);
        RestartedIds().Should().NotIntersectWith(elsewhere);
    }

    [Fact]
    public async Task Recovery_waits_for_the_next_replica_and_handles_its_loss_too()
    {
        var first = replicas.Publish();
        var firstBound = Bind(first, 2);
        var recovery = await StartedAsync();
        Expect(2);
        await replicas.ObservedAsync(first).WaitAsync(HangGuard);
        await replicas.LoseAsync(first);
        await restartCount.Task.WaitAsync(HangGuard);
        RestartedIds().Should().BeEquivalentTo(firstBound);

        Expect(1);
        var second = replicas.Publish();
        var secondBound = Bind(second, 1);
        await replicas.ObservedAsync(second).WaitAsync(HangGuard);
        await replicas.LoseAsync(second);
        await restartCount.Task.WaitAsync(HangGuard);

        RestartedIds().Should().BeEquivalentTo(firstBound.Concat(secondBound));
        await recovery.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task With_two_pools_published_the_loss_of_one_restarts_only_the_instances_bound_to_its_replica()
    {
        var first = replicas.Publish();
        var second = replicas.PublishIn(ExtraPool);
        var firstBound = Bind(first, 2);
        var secondBound = Bind(second, 3);
        var recovery = await StartedAsync();
        Expect(3);
        await replicas.ObservedAsync(first).WaitAsync(HangGuard);
        await replicas.ObservedAsync(second).WaitAsync(HangGuard);

        await replicas.LoseAsync(second);
        await restartCount.Task.WaitAsync(HangGuard);
        await recovery.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        RestartedIds().Should().BeEquivalentTo(secondBound);
        RestartedIds().Should().NotIntersectWith(firstBound);
    }

    [Fact]
    public async Task The_loss_of_a_replica_names_its_own_pool_in_the_log()
    {
        var replica = replicas.PublishIn(ExtraPool);
        Bind(replica, 1);
        var logger = new RecordingLogger<PoolLossRecovery>();
        await StartedAsync(logger);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);

        var entry = await logger.WaitForAsync("was lost", HangGuard);
        entry.Should().NotBeNull();
        entry!.Value.Message.Should().Contain($"Pool {ExtraPool} was lost");
    }

    [Fact]
    public async Task A_session_the_backend_closed_is_followed_by_an_Information_line_naming_the_reason()
    {
        var replica = replicas.PublishIn(ExtraPool);
        Bind(replica, 2);
        sessions.TryTakeCloseReason(replica.ReplicaId, out Arg.Any<string?>())
            .Returns(call =>
            {
                call[1] = "its token was rotated";
                return true;
            });
        var logger = new RecordingLogger<PoolLossRecovery>();
        Expect(2);
        await StartedAsync(logger);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await restartCount.Task.WaitAsync(HangGuard);

        var line = logger.Entries.Single(entry => entry.Message.StartsWith($"Pool {ExtraPool} was ", StringComparison.Ordinal));
        line.Level.Should().Be(LogLevel.Information);
        line.Message.Should().Be($"Pool {ExtraPool} was closed (its token was rotated); restarting its 2 plugin instances.");
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_walk_logs_no_Warning_for_a_restart_that_met_no_pool()
    {
        var replica = replicas.PublishIn(ExtraPool);
        var bound = Bind(replica, 2);
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Record(call.Arg<Guid>());
                return (CallResult)new CallResult.Failed($"The pool '{ExtraPool}' is not connected (pool_not_running).", null) { AwayPoolId = ExtraPool };
            });
        var logger = new RecordingLogger<PoolLossRecovery>();
        Expect(2);
        await StartedAsync(logger);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await restartCount.Task.WaitAsync(HangGuard);
        await Spin.UntilAsync(() => logger.Entries.Count(entry => entry.Message.Contains("met no pool", StringComparison.Ordinal)) == 2, HangGuard);

        RestartedIds().Should().BeEquivalentTo(bound);
        logger.Entries.Where(entry => entry.Message.Contains("met no pool", StringComparison.Ordinal)).Should().OnlyContain(entry => entry.Level == LogLevel.Debug);
        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("did not succeed", StringComparison.Ordinal));
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task The_walk_logs_no_Warning_for_a_restart_that_ended_on_a_replica_that_does_not_host_the_pool()
    {
        var replica = replicas.PublishIn(ExtraPool);
        var bound = Bind(replica, 2);
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Record(call.Arg<Guid>());
                return (CallResult)new CallResult.NotStarted(NotStartedReason.NotPoolHost);
            });
        var logger = new RecordingLogger<PoolLossRecovery>();
        Expect(2);
        await StartedAsync(logger);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await restartCount.Task.WaitAsync(HangGuard);
        await Spin.UntilAsync(() => logger.Entries.Count(entry => entry.Message.Contains("met no pool", StringComparison.Ordinal)) == 2, HangGuard);

        RestartedIds().Should().BeEquivalentTo(bound);
        logger.Entries.Where(entry => entry.Message.Contains("met no pool", StringComparison.Ordinal)).Should().OnlyContain(entry => entry.Level == LogLevel.Debug);
        logger.Entries.Should().NotContain(entry => entry.Message.Contains("did not succeed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_restart_that_ended_on_a_replica_that_does_not_host_the_pool_records_the_outage_of_each_instance()
    {
        var replica = replicas.PublishIn(ExtraPool);
        var bound = Bind(replica, 2);
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Record(call.Arg<Guid>());
                return (CallResult)new CallResult.NotStarted(NotStartedReason.NotPoolHost);
            });
        Expect(2);
        await StartedAsync();
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await restartCount.Task.WaitAsync(HangGuard);
        await Spin.UntilAsync(() => lossOutage.ReceivedCalls().Count() == 2, HangGuard);

        foreach (var instanceId in bound)
        {
            lossOutage.Received(1).NotePoolLost(instanceId);
        }
    }

    [Fact]
    public async Task A_restart_that_succeeded_or_failed_for_another_reason_records_no_pool_outage()
    {
        var replica = replicas.PublishIn(ExtraPool);
        Bind(replica, 2);
        var answers = new Queue<CallResult>([new CallResult.Ok(null), new CallResult.Failed("the pool refused the start", null)]);
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Record(call.Arg<Guid>());
                lock (gate)
                {
                    return answers.Dequeue();
                }
            });
        Expect(2);
        await StartedAsync();
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await restartCount.Task.WaitAsync(HangGuard);
        await StopAllAsync();

        lossOutage.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_lost_session_keeps_its_Warning()
    {
        var replica = replicas.PublishIn(ExtraPool);
        Bind(replica, 2);
        var logger = new RecordingLogger<PoolLossRecovery>();
        Expect(2);
        await StartedAsync(logger);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await restartCount.Task.WaitAsync(HangGuard);

        var line = logger.Entries.Single(entry => entry.Message.StartsWith($"Pool {ExtraPool} was ", StringComparison.Ordinal));
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().Be($"Pool {ExtraPool} was lost; restarting its 2 plugin instances.");
    }

    [Fact]
    public async Task A_replica_published_while_a_restart_wave_of_an_earlier_loss_runs_is_observed_and_its_later_loss_handled()
    {
        var first = replicas.Publish();
        var firstBound = Bind(first, 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                waveEntered.TrySetResult();
                await release.Task;
                return await Record(call.Arg<Guid>());
            });
        var recovery = await StartedAsync();
        await replicas.ObservedAsync(first).WaitAsync(HangGuard);
        await replicas.LoseAsync(first);
        await waveEntered.Task.WaitAsync(HangGuard);

        var second = replicas.PublishIn(ExtraPool);
        var secondBound = Bind(second, 2);
        await replicas.ObservedAsync(second).WaitAsync(HangGuard);
        Expect(3);
        await replicas.LoseAsync(second);
        release.SetResult();
        await restartCount.Task.WaitAsync(HangGuard);
        await recovery.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        RestartedIds().Should().BeEquivalentTo(firstBound.Concat(secondBound));
    }

    [Fact]
    public async Task A_replica_published_before_the_service_started_is_observed()
    {
        var replica = replicas.PublishIn(ExtraPool);
        var bound = Bind(replica, 2);
        Expect(2);
        var recovery = await StartedAsync();
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await restartCount.Task.WaitAsync(HangGuard);
        await recovery.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        RestartedIds().Should().BeEquivalentTo(bound);
    }

    [Fact]
    public async Task A_publish_racing_the_start_of_the_service_is_observed_exactly_once()
    {
        var directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
        using var lost = new CancellationTokenSource();
        var replica = new PoolReplica(ExtraPool, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), lost.Token);
        var bound = Bind(replica, 2);
        var logger = new RecordingLogger<PoolLossRecovery>();
        var spy = new ObservedReplicas(directory);
        var recovery = new PoolLossRecovery(spy, instances, manager, sessions, lossOutage, logger);
        services.Add(recovery);
        Expect(2);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishing = Task.Run(async () =>
        {
            await go.Task;
            return directory.Publish(replica, _ => { }, lost.Token);
        });
        var starting = Task.Run(async () =>
        {
            await go.Task;
            await recovery.StartAsync(CancellationToken.None);
        });

        go.SetResult();
        await Task.WhenAll(publishing, starting).WaitAsync(HangGuard);
        await spy.FirstServedAsync(HangGuard);
        await lost.CancelAsync();
        await restartCount.Task.WaitAsync(HangGuard);
        await recovery.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        RestartedIds().Should().BeEquivalentTo(bound);
        logger.Entries.Count(entry => entry.Message.StartsWith($"Pool {ExtraPool} was lost")).Should().Be(1);
        (await publishing).Dispose();
    }

    [Fact]
    public async Task No_restart_is_requested_after_the_service_is_stopped()
    {
        var replica = replicas.Publish();
        Bind(replica, 2);
        var recovery = await StartedAsync();
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await recovery.StopAsync(CancellationToken.None);
        await replicas.LoseAsync(replica);

        await manager.DidNotReceiveWithAnyArgs().RestartInstanceWithResultAsync(default, default);
    }

    [Fact]
    public async Task A_restart_that_does_not_succeed_is_logged_with_its_reason()
    {
        var replica = replicas.Publish();
        Bind(replica, 1);
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<CallResult>(new CallResult.Failed("the pool refused the start", null)));
        var logger = new RecordingLogger<PoolLossRecovery>();
        await StartedAsync(logger);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);

        var entry = await logger.WaitForAsync("the pool refused the start", HangGuard);
        entry.Should().NotBeNull();
        entry!.Value.Level.Should().Be(LogLevel.Warning);
    }

    public static TheoryData<CallResult, string> ResultsWithTheirText() => new()
    {
        { new CallResult.Failed("the pool refused the start", null), "Failed: the pool refused the start." },
        { new CallResult.Failed("the pool refused the start.", null), "Failed: the pool refused the start." },
        { new CallResult.Failed("the pool refused the start...", null), "Failed: the pool refused the start." },
        { new CallResult.FailedToStop("the stop timed out.", null), "FailedToStop: the stop timed out." },
        { new CallResult.Refused(RefusalKind.LeaseLost), "Refused: LeaseLost." },
        { new CallResult.NotStarted(NotStartedReason.RowGone), "NotStarted: RowGone." },
        { new CallResult.Cancelled(), "Cancelled." },
    };

    [Theory]
    [MemberData(nameof(ResultsWithTheirText))]
    public async Task A_result_that_does_not_succeed_is_logged_ending_with_exactly_one_full_stop(CallResult result, string text)
    {
        var replica = replicas.Publish();
        Bind(replica, 1);
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(result));
        var logger = new RecordingLogger<PoolLossRecovery>();
        await StartedAsync(logger);
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);

        var entry = await logger.WaitForAsync("did not succeed", HangGuard);
        entry.Should().NotBeNull();
        entry!.Value.Message.Should().EndWith($"did not succeed: {text}").And.NotEndWith("..");
    }

    [Fact]
    public async Task At_most_the_restart_parallelism_instances_restart_at_once()
    {
        var replica = replicas.Publish();
        const int count = PoolLossRecovery.RestartParallelism + 3;
        Bind(replica, count);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var peak = 0;
        var running = 0;
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref peak, now);
                if (Interlocked.Increment(ref entered) >= PoolLossRecovery.RestartParallelism)
                {
                    allEntered.TrySetResult();
                }

                await release.Task;
                Interlocked.Decrement(ref running);
                return await Record(call.Arg<Guid>());
            });
        Expect(count);
        var recovery = await StartedAsync();
        await replicas.ObservedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await allEntered.Task.WaitAsync(HangGuard);
        release.SetResult();
        await restartCount.Task.WaitAsync(HangGuard);

        peak.Should().Be(PoolLossRecovery.RestartParallelism);
        await recovery.StopAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAllAsync();
        foreach (var service in services)
        {
            service.Dispose();
        }

        replicas.Dispose();
    }

    private async Task StopAllAsync()
    {
        foreach (var service in services)
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    private async Task<PoolLossRecovery> StartedAsync(ILogger<PoolLossRecovery>? logger = null)
    {
        var recovery = new PoolLossRecovery(replicas, instances, manager, sessions, lossOutage, logger ?? NullLogger<PoolLossRecovery>.Instance);
        services.Add(recovery);
        await recovery.StartAsync(CancellationToken.None);
        return recovery;
    }

    private void Expect(int count)
    {
        restartCount = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            expected = restarted.Count + count;
            if (restarted.Count >= expected)
            {
                restartCount.TrySetResult(restarted.Count);
            }
        }
    }

    private Task<CallResult> Record(Guid instanceId)
    {
        lock (gate)
        {
            restarted.Add(instanceId);
            if (restarted.Count >= expected)
            {
                restartCount.TrySetResult(restarted.Count);
            }
        }

        return Task.FromResult<CallResult>(new CallResult.Ok(null));
    }

    private List<Guid> RestartedIds()
    {
        lock (gate)
        {
            return restarted.ToList();
        }
    }

    private List<Guid> Bind(PoolReplica replica, int count) => Bind(replica.ReplicaId, count);

    private List<Guid> Bind(PoolReplicaId replicaId, int count)
    {
        var host = Substitute.For<IPluginHostServices>();
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
        {
            instances.Bind(new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, replicaId, host));
        }

        return ids;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        do
        {
            seen = Volatile.Read(ref target);
            if (seen >= value)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, value, seen) != seen);
    }
}
