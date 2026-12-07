using AwesomeAssertions;
using Reeve.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Mutex;

public sealed class ClusterMutexDisposalTests
{
    private static (Func<ReleaseCall, Task<bool>> Script, TaskCompletionSource Entered, TaskCompletionSource Open) GatedRelease()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (async _ =>
        {
            entered.TrySetResult();
            await open.Task.WaitAsync(MutexRig.Bound);
            return true;
        }, entered, open);
    }

    [Fact]
    public async Task Dispose_awaits_the_release()
    {
        await using var rig = new MutexRig();
        var (script, entered, open) = GatedRelease();
        rig.Slots.ReleaseScript = script;
        var mutex = await rig.AcquireAsync("k");

        var dispose = mutex.DisposeAsync().AsTask();
        await entered.Task.WaitAsync(MutexRig.Bound);

        dispose.IsCompleted.Should().BeFalse("the release has not answered");
        mutex.Lost.IsCancellationRequested.Should().BeTrue("disposal fires lost before it releases");
        open.SetResult();
        await dispose.WaitAsync(MutexRig.Bound);
        rig.Slots.Releases.Should().ContainSingle().Which.Should().Be(new ReleaseCall("k", mutex.Token, rig.Slots.Granted.Single()));
    }

    [Fact]
    public async Task Dispose_fires_lost_and_it_stays_cancelled()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");

        await mutex.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        mutex.Lost.IsCancellationRequested.Should().BeTrue();
        (await mutex.IsValidAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Dispose_stops_the_renewal_loop_and_the_phase_watch()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");

        await mutex.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        await rig.AdvanceAsync(TimeSpan.FromSeconds(30));
        await rig.Slots.AssertNoRenewalAsync();
        rig.Phase.Waiting.Should().Be(0);
    }

    [Fact]
    public async Task A_released_key_is_free_for_a_re_acquire()
    {
        await using var rig = new MutexRig();
        var first = await rig.AcquireAsync("k");

        await first.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        var second = await rig.TryAcquireAsync("k");
        second.Should().NotBeNull("the release was awaited, so the key is already free");
        await second!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_failing_release_does_not_fail_the_dispose(int failure)
    {
        await using var rig = new MutexRig();
        rig.Slots.ReleaseScript = _ => failure switch
        {
            0 => throw new InvalidOperationException("transaction open"),
            1 => throw new CommitOutcomeUnknownException("unknown"),
            _ => Task.FromResult(false),
        };
        var mutex = await rig.AcquireAsync("k");

        var dispose = async () => await mutex.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        await dispose.Should().NotThrowAsync();
        mutex.Lost.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Dispose_twice_releases_once()
    {
        await using var rig = new MutexRig();
        var mutex = await rig.AcquireAsync("k");

        await mutex.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        await mutex.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        rig.Slots.Releases.Should().ContainSingle();
    }

    [Fact]
    public async Task Concurrent_disposes_both_wait_for_the_release()
    {
        await using var rig = new MutexRig();
        var (script, entered, open) = GatedRelease();
        rig.Slots.ReleaseScript = script;
        var mutex = await rig.AcquireAsync("k");

        var first = mutex.DisposeAsync().AsTask();
        await entered.Task.WaitAsync(MutexRig.Bound);
        var second = mutex.DisposeAsync().AsTask();

        second.IsCompleted.Should().BeFalse("the second caller waits for the release the first started");
        open.SetResult();
        await Task.WhenAll(first, second).WaitAsync(MutexRig.Bound);
        rig.Slots.Releases.Should().ContainSingle();
    }

    [Fact]
    public async Task Dispose_racing_a_renewal_releases_after_it()
    {
        await using var rig = new MutexRig();
        rig.Slots.RenewScript = async (_, cancellation) =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return SlotRenewResult.Renewed;
        };
        var mutex = await rig.AcquireAsync("k");
        await rig.TickAsync();

        await mutex.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        var order = rig.Slots.Order.Select(entry => entry.Kind).ToList();
        order.Should().Equal("acquire", "renew", "release");
    }

    [Theory]
    [InlineData(SlotRenewResult.Ended)]
    [InlineData(SlotRenewResult.NotServing)]
    public async Task Dispose_after_a_finished_tenure_still_asks_for_the_release(SlotRenewResult answer)
    {
        await using var rig = new MutexRig();
        rig.Slots.RenewScript = (_, _) => Task.FromResult(answer);
        var mutex = await rig.AcquireAsync("k");
        await rig.TickAsync();
        await MutexRig.LostAsync(mutex);

        await mutex.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        rig.Slots.Releases.Should().ContainSingle().Which.Token.Should().Be(rig.Slots.Granted.Single());
    }

    [Fact]
    public async Task Dispose_releases_only_after_the_renewal_in_flight_has_returned()
    {
        await using var rig = new MutexRig();
        var returned = 0;
        var unwinding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Slots.RenewScript = async (_, cancellation) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellation);
            }
            finally
            {
                await unwinding.Task.WaitAsync(MutexRig.Bound, CancellationToken.None);
                Volatile.Write(ref returned, 1);
            }

            return SlotRenewResult.Renewed;
        };
        var returnedAtRelease = -1;
        rig.Slots.ReleaseScript = _ =>
        {
            returnedAtRelease = Volatile.Read(ref returned);
            return Task.FromResult(true);
        };
        var mutex = await rig.AcquireAsync("k");
        await rig.TickAsync();

        var dispose = mutex.DisposeAsync().AsTask();

        rig.Slots.Releases.Should().BeEmpty("the renewal call is still unwinding");
        dispose.IsCompleted.Should().BeFalse();
        unwinding.SetResult();
        await dispose.WaitAsync(MutexRig.Bound);

        returnedAtRelease.Should().Be(1, "the release waits for the renewal call to end");
    }
}
