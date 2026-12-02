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
        var mutex = await rig.AcquireAsync("k");
        await rig.AdvanceAsync(rig.Options.RenewInterval);
        await rig.Slots.NextRenewAsync();
        await rig.AdvanceAsync(TimeSpan.FromSeconds(3));

        mutex.RemainingValidity.Should().Be(Full - TimeSpan.FromSeconds(3), "the renewal started when the interval ended, so three seconds have passed since");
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
