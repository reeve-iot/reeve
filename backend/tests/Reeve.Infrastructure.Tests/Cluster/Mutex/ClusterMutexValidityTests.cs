using AwesomeAssertions;
using Reeve.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Mutex;

public sealed class ClusterMutexValidityTests
{
    private static readonly TimeSpan Full = TimeSpan.FromSeconds(27);

    [Fact]
    public async Task Remaining_validity_counts_down_from_the_grant()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");
        mutex.RemainingValidity.Should().Be(Full);

        await rig.AdvanceAsync(TimeSpan.FromSeconds(4));

        mutex.RemainingValidity.Should().Be(TimeSpan.FromSeconds(23));
    }

    [Fact]
    public async Task A_renewal_restores_the_validity_from_the_start_of_that_renewal()
    {
        await using var rig = new MutexRig();
        var answer = new TaskCompletionSource<SlotRenewResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        rig.Slots.RenewScript = async (_, cancellation) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return await answer.Task.WaitAsync(cancellation);
            }

            await Task.Delay(Timeout.Infinite, cancellation);
            return SlotRenewResult.Renewed;
        };
        var mutex = await rig.AcquireAsync("k");

        await rig.TickAsync();
        await rig.AdvanceAsync(TimeSpan.FromSeconds(5));
        answer.SetResult(SlotRenewResult.Renewed);
        await rig.TickAsync();

        mutex.RemainingValidity.Should().Be(TimeSpan.FromSeconds(12), "the renewal started at 10 s and the clock is at 25 s, whatever time its answer came");

        await rig.AdvanceAsync(TimeSpan.FromSeconds(12) - TimeSpan.FromTicks(1));
        mutex.RemainingValidity.Should().Be(TimeSpan.FromTicks(1));
        mutex.Lost.IsCancellationRequested.Should().BeFalse();
        await rig.AdvanceAsync(TimeSpan.FromTicks(1));

        mutex.RemainingValidity.Should().Be(TimeSpan.Zero);
        mutex.Lost.IsCancellationRequested.Should().BeTrue();
    }

    [Theory]
    [InlineData("fence")]
    [InlineData("drain")]
    [InlineData("disposal")]
    public async Task Remaining_validity_is_zero_once_lost(string how)
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");

        switch (how)
        {
            case "fence":
                rig.Phase.Set(ReplicaPhase.Fencing);
                await MutexRig.LostAsync(mutex);
                break;
            case "drain":
                rig.Phase.Set(ReplicaPhase.Draining);
                await MutexRig.LostAsync(mutex);
                break;
            default:
                await mutex.DisposeAsync();
                break;
        }

        mutex.RemainingValidity.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_read_past_the_deadline_answers_zero_and_the_mutex_is_lost()
    {
        await using var rig = new MutexRig(time => new TicksOnly(time));
        rig.Slots.RenewScript = async (_, cancellation) =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return SlotRenewResult.Renewed;
        };
        var mutex = await rig.AcquireAsync("k");

        await rig.AdvanceAsync(Full - TimeSpan.FromTicks(1));
        mutex.RemainingValidity.Should().Be(TimeSpan.FromTicks(1));
        await rig.AdvanceAsync(TimeSpan.FromTicks(1));

        mutex.RemainingValidity.Should().Be(TimeSpan.Zero);
        mutex.Lost.IsCancellationRequested.Should().BeTrue();
    }
}
