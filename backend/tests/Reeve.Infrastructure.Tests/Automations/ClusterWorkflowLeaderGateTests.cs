using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class ClusterWorkflowLeaderGateTests
{
    private const string Key = "WorkflowVersionRetention_Leader";

    [Fact]
    public async Task The_work_runs_under_the_mutex_which_is_released_afterwards()
    {
        await using var rig = new MutexRig();
        var heldDuringWork = false;

        await Run(Gate(rig), _ =>
        {
            heldDuringWork = rig.Slots.Acquires.Count == 1 && rig.Slots.Releases.Count == 0;
            return Task.CompletedTask;
        });

        heldDuringWork.Should().BeTrue();
        rig.Slots.Acquires.Should().ContainSingle().Which.Key.Should().Be(Key);
        rig.Slots.Releases.Should().ContainSingle();
    }

    [Fact]
    public async Task Work_that_throws_releases_the_mutex_and_the_next_take_runs()
    {
        await using var rig = new MutexRig();
        var gate = Gate(rig);
        var next = false;

        await FluentActions.Awaiting(() => Run(gate, _ => throw new InvalidOperationException("the sweep failed")))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("the sweep failed");
        await Run(gate, _ =>
        {
            next = true;
            return Task.CompletedTask;
        });

        next.Should().BeTrue();
        rig.Slots.Releases.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(ReplicaPhase.Fenced)]
    [InlineData(ReplicaPhase.Draining)]
    public async Task No_mutex_skips_the_work(ReplicaPhase phase)
    {
        await using var rig = new MutexRig(phase: phase);
        var ran = false;

        await Run(Gate(rig), _ =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        ran.Should().BeFalse();
    }

    [Fact]
    public async Task Another_replica_skips_the_work_while_the_key_is_held()
    {
        await using var rig = new MutexRig();
        var peer = new ClusterWorkflowLeaderGate(new ClusterMutexProvider(
            rig.Slots, new FakePhase(ReplicaPhase.Serving), rig.Clock, Options.Create(new ClusterOptions()),
            Options.Create(rig.Options), NullLogger<ClusterMutex>.Instance));
        var ranOnPeer = false;

        await Run(Gate(rig), _ => Run(peer, _ =>
        {
            ranOnPeer = true;
            return Task.CompletedTask;
        }));

        ranOnPeer.Should().BeFalse();
    }

    [Fact]
    public async Task A_second_take_of_a_running_key_in_one_process_returns_without_work()
    {
        await using var rig = new MutexRig();
        var gate = Gate(rig);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Run(gate, async _ =>
        {
            entered.SetResult();
            await release.Task;
        });
        await entered.Task.WaitAsync(MutexRig.Bound);
        var second = false;

        await Run(gate, _ =>
        {
            second = true;
            return Task.CompletedTask;
        });
        release.SetResult();
        await first;

        second.Should().BeFalse();
        rig.Slots.Acquires.Should().ContainSingle();
    }

    [Fact]
    public async Task A_mutex_lost_during_the_work_ends_it_as_lost_leadership_and_not_as_a_cancellation()
    {
        await using var rig = new MutexRig();

        var run = () => Run(Gate(rig), async token =>
        {
            rig.Phase.Set(ReplicaPhase.Fencing);
            await Task.Delay(Timeout.InfiniteTimeSpan, token).WaitAsync(MutexRig.Bound, CancellationToken.None);
        });

        var thrown = await run.Should().ThrowAsync<WorkflowSweepLeadershipLostException>();
        thrown.Which.Should().NotBeAssignableTo<OperationCanceledException>();
        thrown.Which.Message.Should().Contain(Key);
    }

    [Fact]
    public async Task A_cancelled_caller_stays_a_cancellation()
    {
        await using var rig = new MutexRig();
        using var caller = new CancellationTokenSource();

        var run = () => Gate(rig).RunUnderLeaderAsync(Key, async token =>
        {
            await caller.CancelAsync();
            token.ThrowIfCancellationRequested();
        }, caller.Token).WaitAsync(MutexRig.Bound);

        await run.Should().ThrowAsync<OperationCanceledException>();
        rig.Slots.Releases.Should().ContainSingle();
    }

    private static ClusterWorkflowLeaderGate Gate(MutexRig rig) => new(rig.Provider);

    private static Task Run(ClusterWorkflowLeaderGate gate, Func<CancellationToken, Task> work) =>
        gate.RunUnderLeaderAsync(Key, work, CancellationToken.None).WaitAsync(MutexRig.Bound);
}
