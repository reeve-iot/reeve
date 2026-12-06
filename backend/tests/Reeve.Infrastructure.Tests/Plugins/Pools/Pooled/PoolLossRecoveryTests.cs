using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PoolLossRecoveryTests : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ControllableReplicas replicas = new();
    private readonly PooledBindings instances = new();
    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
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
        await replicas.ServedAsync(replica).WaitAsync(HangGuard);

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
        var recovery = new PoolLossRecovery(replicas, bindings, manager, NullLogger<PoolLossRecovery>.Instance);
        services.Add(recovery);
        await recovery.StartAsync(CancellationToken.None);
        await replicas.ServedAsync(replica).WaitAsync(HangGuard);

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
        await replicas.ServedAsync(replica).WaitAsync(HangGuard);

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
        await replicas.ServedAsync(replica).WaitAsync(HangGuard);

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
        await replicas.ServedAsync(first).WaitAsync(HangGuard);
        await replicas.LoseAsync(first);
        await restartCount.Task.WaitAsync(HangGuard);
        RestartedIds().Should().BeEquivalentTo(firstBound);

        Expect(1);
        var second = replicas.Publish();
        var secondBound = Bind(second, 1);
        await replicas.ServedAsync(second).WaitAsync(HangGuard);
        await replicas.LoseAsync(second);
        await restartCount.Task.WaitAsync(HangGuard);

        RestartedIds().Should().BeEquivalentTo(firstBound.Concat(secondBound));
        await recovery.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task No_restart_is_requested_after_the_service_is_stopped()
    {
        var replica = replicas.Publish();
        Bind(replica, 2);
        var recovery = await StartedAsync();
        await replicas.ServedAsync(replica).WaitAsync(HangGuard);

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
        await replicas.ServedAsync(replica).WaitAsync(HangGuard);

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
        await replicas.ServedAsync(replica).WaitAsync(HangGuard);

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
        await replicas.ServedAsync(replica).WaitAsync(HangGuard);

        await replicas.LoseAsync(replica);
        await allEntered.Task.WaitAsync(HangGuard);
        release.SetResult();
        await restartCount.Task.WaitAsync(HangGuard);

        peak.Should().Be(PoolLossRecovery.RestartParallelism);
        await recovery.StopAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var service in services)
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }

        replicas.Dispose();
    }

    private async Task<PoolLossRecovery> StartedAsync(ILogger<PoolLossRecovery>? logger = null)
    {
        var recovery = new PoolLossRecovery(replicas, instances, manager, logger ?? NullLogger<PoolLossRecovery>.Instance);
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
