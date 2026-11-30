using AwesomeAssertions;
using Reeve.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Mutex;

public sealed class ClusterMutexLostTests
{
    [Theory]
    [InlineData(ReplicaPhase.Fencing)]
    [InlineData(ReplicaPhase.Fenced)]
    [InlineData(ReplicaPhase.Draining)]
    [InlineData(ReplicaPhase.Exited)]
    public async Task A_phase_that_is_not_serving_fires_lost(ReplicaPhase phase)
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");

        rig.Phase.Set(phase);

        await MutexRig.LostAsync(mutex);
        (await mutex.IsValidAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Drain_start_fires_lost_but_keeps_the_slot()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");

        rig.Phase.Set(ReplicaPhase.Draining);
        await MutexRig.LostAsync(mutex);

        rig.Slots.Releases.Should().BeEmpty("the holder hands over by releasing, after its effects stopped");
        rig.Slots.ValidRows("k").Should().Be(1);
        (await rig.TryAcquireAsync("k")).Should().BeNull("a peer cannot take the key until the holder releases it");
    }

    [Fact]
    public async Task A_serving_phase_leaves_the_mutex_valid()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");

        for (var i = 0; i < 5; i++)
        {
            await rig.TickAsync();
        }

        mutex.Lost.IsCancellationRequested.Should().BeFalse();
        rig.Phase.Waiting.Should().Be(1, "one wait on the phase is outstanding, not a loop of them");
    }

    [Fact]
    public async Task An_old_mutex_stays_invalid_after_a_fence_and_readmission()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");

        rig.Phase.Set(ReplicaPhase.Fencing);
        await MutexRig.LostAsync(mutex);
        rig.Phase.Set(ReplicaPhase.Fenced);
        rig.Phase.Set(ReplicaPhase.Serving);
        await rig.TickAsync();
        await rig.TickAsync();

        (await mutex.IsValidAsync()).Should().BeFalse("the phase is back and no renewal failed, yet the tenure is not renewed");
        mutex.Lost.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_pause_past_the_deadline_reads_invalid_at_once()
    {
        await using var rig = new MutexRig(time => new TicksOnly(time));
        rig.Slots.RenewScript = async (_, cancellation) =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return SlotRenewResult.Renewed;
        };
        var mutex = await rig.AcquireAsync("k");

        await rig.AdvanceAsync(TimeSpan.FromSeconds(27) - TimeSpan.FromTicks(1));
        (await mutex.IsValidAsync()).Should().BeTrue();
        await rig.AdvanceAsync(TimeSpan.FromTicks(1));

        (await mutex.IsValidAsync()).Should().BeFalse("the deadline passed on the monotonic clock, and no timer or loop has run since");
    }

    [Fact]
    public async Task A_pause_past_the_deadline_fires_lost_on_resume()
    {
        await using var rig = new MutexRig();
        rig.Slots.RenewScript = (_, _) => Task.FromResult(SlotRenewResult.Unknown);
        var mutex = await rig.AcquireAsync("k");

        await rig.AdvanceAsync(TimeSpan.FromMinutes(2));

        await MutexRig.LostAsync(mutex);
        (await mutex.IsValidAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_lost_callback_that_throws_does_not_stop_the_others_or_escape()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var thrower = mutex.Lost.Register(() => throw new InvalidOperationException("holder bug"));
        using var observer = mutex.Lost.Register(() => second.TrySetResult());

        rig.Phase.Set(ReplicaPhase.Draining);

        await second.Task.WaitAsync(MutexRig.Bound);
        await mutex.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
    }

    [Fact]
    public async Task A_mutex_read_as_invalid_for_its_deadline_is_lost_and_stays_so()
    {
        await using var rig = new MutexRig(time => new TicksOnly(time));
        var answer = new TaskCompletionSource<SlotRenewResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Slots.RenewScript = async (_, cancellation) =>
        {
            var result = await answer.Task.WaitAsync(cancellation);
            answered.TrySetResult();
            return result;
        };
        var mutex = await rig.AcquireAsync("k");
        await rig.TickAsync();
        await rig.AdvanceAsync(TimeSpan.FromSeconds(20));

        (await mutex.IsValidAsync()).Should().BeFalse();

        mutex.Lost.IsCancellationRequested.Should().BeTrue("a read of invalid is final: it is Lost, whatever the stalled timer has not yet done");
        answer.SetResult(SlotRenewResult.Renewed);
        await answered.Task.WaitAsync(MutexRig.Bound);
        await mutex.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        (await mutex.IsValidAsync()).Should().BeFalse();
    }
}
