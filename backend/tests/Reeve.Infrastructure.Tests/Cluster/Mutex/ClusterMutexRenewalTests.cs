using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Mutex;

public sealed class ClusterMutexRenewalTests
{
    [Fact]
    public async Task The_slot_is_renewed_every_interval_with_the_acquired_token()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");

        await rig.AdvanceAsync(TimeSpan.FromSeconds(9));
        await rig.Slots.AssertNoRenewalAsync();
        await rig.TickAsync();
        await rig.AdvanceAsync(TimeSpan.FromSeconds(10));
        await rig.Slots.NextRenewAsync();

        rig.Slots.Renews.Should().HaveCount(2).And.OnlyContain(
            call => call.Key == "k" && call.Id == mutex.Token && call.Token == rig.Slots.Granted.Single() && call.Ttl == TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Renewals_keep_the_mutex_valid_past_its_first_deadline()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");

        for (var i = 0; i < 10; i++)
        {
            await rig.TickAsync();
        }

        (await mutex.IsValidAsync()).Should().BeTrue("a hundred seconds in, the deadline moved with each renewal");
        mutex.Lost.IsCancellationRequested.Should().BeFalse();
        rig.Slots.ValidRows("k").Should().Be(1);
    }

    [Fact]
    public async Task IsValidAsync_is_a_local_read()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");
        var calls = rig.Slots.Order.Count;

        for (var i = 0; i < 50; i++)
        {
            await mutex.IsValidAsync();
        }

        rig.Slots.Order.Count.Should().Be(calls, "validity is answered from the deadline and the loss flag, without a round trip");
    }

    [Theory]
    [InlineData(SlotRenewResult.Ended)]
    [InlineData(SlotRenewResult.NotServing)]
    public async Task A_renewal_that_ends_the_tenure_fires_lost_and_stops_the_loop(SlotRenewResult answer)
    {
        await using var rig = new MutexRig();
        rig.Slots.RenewScript = (_, _) => Task.FromResult(answer);
        var mutex = await rig.AcquireAsync("k");

        await rig.TickAsync();

        await MutexRig.LostAsync(mutex);
        (await mutex.IsValidAsync()).Should().BeFalse();
        await rig.AdvanceAsync(TimeSpan.FromSeconds(10));
        await rig.Slots.AssertNoRenewalAsync();
    }

    [Fact]
    public async Task An_unknown_renewal_before_the_deadline_does_not_fire_lost()
    {
        await using var rig = new MutexRig();
        var answers = new Queue<SlotRenewResult>([SlotRenewResult.Unknown, SlotRenewResult.Renewed, SlotRenewResult.Renewed]);
        rig.Slots.RenewScript = (_, _) => Task.FromResult(answers.Dequeue());
        var mutex = await rig.AcquireAsync("k");

        await rig.TickAsync();
        await rig.TickAsync();
        await rig.TickAsync();

        mutex.Lost.IsCancellationRequested.Should().BeFalse("the next interval retried and the deadline had not passed");
        (await mutex.IsValidAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_failing_renewal_before_the_deadline_does_not_fire_lost_and_the_loop_survives()
    {
        await using var rig = new MutexRig();
        var calls = 0;
        rig.Slots.RenewScript = (_, _) => ++calls == 1 ? throw new InvalidOperationException("connection reset") : Task.FromResult(SlotRenewResult.Renewed);
        var mutex = await rig.AcquireAsync("k");

        await rig.TickAsync();
        await rig.TickAsync();
        await rig.TickAsync();

        mutex.Lost.IsCancellationRequested.Should().BeFalse();
        (await mutex.IsValidAsync()).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renewals_that_never_succeed_fire_lost_at_the_deadline(bool throws)
    {
        await using var rig = new MutexRig();
        rig.Slots.RenewScript = (_, _) => throws ? throw new InvalidOperationException("down") : Task.FromResult(SlotRenewResult.Unknown);
        var mutex = await rig.AcquireAsync("k");

        await rig.TickAsync();
        await rig.TickAsync();
        mutex.Lost.IsCancellationRequested.Should().BeFalse("seven seconds of the validity are left");
        await rig.AdvanceAsync(TimeSpan.FromSeconds(7) - TimeSpan.FromTicks(1));
        (await mutex.IsValidAsync()).Should().BeTrue("the deadline is time to live minus the safety margin after the start");

        await rig.AdvanceAsync(TimeSpan.FromTicks(1));

        mutex.Lost.IsCancellationRequested.Should().BeTrue();
        (await mutex.IsValidAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_hung_renewal_does_not_hold_lost_past_the_deadline()
    {
        await using var rig = new MutexRig();
        rig.Slots.RenewScript = async (_, cancellation) =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return SlotRenewResult.Renewed;
        };
        var mutex = await rig.AcquireAsync("k");
        await rig.TickAsync();

        await rig.AdvanceAsync(TimeSpan.FromSeconds(17));

        mutex.Lost.IsCancellationRequested.Should().BeTrue("the deadline does not wait for the call to return");
    }

    [Fact]
    public async Task A_late_renewal_does_not_revive_an_expired_mutex()
    {
        await using var rig = new MutexRig(time => new TicksOnly(time));
        var answer = new TaskCompletionSource<SlotRenewResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Slots.RenewScript = (_, cancellation) => answer.Task.WaitAsync(cancellation);
        var mutex = await rig.AcquireAsync("k");
        await rig.TickAsync();

        await rig.AdvanceAsync(TimeSpan.FromSeconds(20));
        answer.SetResult(SlotRenewResult.Renewed);

        await MutexRig.LostAsync(mutex);
        (await mutex.IsValidAsync()).Should().BeFalse("a renewal that started before the deadline passed cannot extend it afterwards");
    }

    [Fact]
    public async Task Renewal_continues_after_lost_until_disposal()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");
        rig.Phase.Set(ReplicaPhase.Draining);
        await MutexRig.LostAsync(mutex);

        await rig.TickAsync();
        await rig.TickAsync();
        await rig.TickAsync();

        rig.Slots.Renews.Count.Should().Be(3, "a draining holder keeps its slot until it releases it");
        rig.Slots.ValidRows("k").Should().Be(1);
        rig.Slots.Releases.Should().BeEmpty();
        (await mutex.IsValidAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task The_deadline_counts_from_the_start_of_a_slow_renewal()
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

        await rig.AdvanceAsync(TimeSpan.FromSeconds(12) - TimeSpan.FromTicks(1));
        (await mutex.IsValidAsync()).Should().BeTrue("the renewal that started at 10 s holds until 37 s");
        await rig.AdvanceAsync(TimeSpan.FromTicks(1));

        (await mutex.IsValidAsync()).Should().BeFalse("the deadline is the renewal's start plus 27 s, not its answer's");
        mutex.Lost.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task The_renewal_does_not_run_in_the_acquirers_execution_context()
    {
        await using var rig = new MutexRig();
        var seen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Slots.RenewScript = (_, _) =>
        {
            seen.TrySetResult(Ambient.Value);
            return Task.FromResult(SlotRenewResult.Renewed);
        };
        Ambient.Value = "request";

        await rig.AcquireAsync("k");
        Ambient.Value = null;
        await rig.TickAsync();

        (await seen.Task.WaitAsync(MutexRig.Bound)).Should().BeNull("a mutex outlives the request that took it, and its renewals are not that request's spans");
    }

    [Fact]
    public async Task A_database_outage_logs_one_warning_not_one_per_interval()
    {
        var logger = new RecordingLogger();
        await using var rig = new MutexRig(logger: logger);
        var outcomes = new Queue<bool>([true, true, true, false, true]);
        rig.Slots.RenewScript = (_, _) => outcomes.Dequeue() ? throw new InvalidOperationException("down") : Task.FromResult(SlotRenewResult.Renewed);
        await rig.AcquireAsync("k");

        for (var i = 0; i < 5; i++)
        {
            await rig.TickAsync();
        }

        SpinWait.SpinUntil(() => logger.Entries.Count(entry => entry.HasException) >= 4, MutexRig.Bound).Should().BeTrue("four renewals failed");
        logger.Entries.Where(entry => entry.Level >= LogLevel.Warning && entry.HasException).Should().HaveCount(2, "one for each outage, not each failed renewal");
    }

    private static readonly AsyncLocal<string?> Ambient = new();
}
