using AwesomeAssertions;
using Reeve.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Mutex;

public sealed class ClusterMutexAcquireTests
{
    [Fact]
    public async Task Acquire_grants_a_mutex_named_by_the_slot_id()
    {
        await using var rig = new MutexRig();

        var mutex = await rig.AcquireAsync("plugin-conn:a");

        mutex.Key.Should().Be("plugin-conn:a");
        mutex.Token.Should().Be(rig.Slots.Acquires.Single().Id);
        (await mutex.IsValidAsync()).Should().BeTrue();
        mutex.Lost.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Acquire_asks_for_a_fresh_id_limit_one_and_the_configured_time_to_live()
    {
        await using var rig = new MutexRig(options: new() { TimeToLive = TimeSpan.FromSeconds(20), RenewInterval = TimeSpan.FromSeconds(5) });

        await rig.AcquireAsync("k");

        var call = rig.Slots.Acquires.Single();
        call.Should().Match<AcquireCall>(c => c.Key == "k" && c.Limit == 1 && c.Ttl == TimeSpan.FromSeconds(20) && c.Id.Length > 0);
    }

    [Fact]
    public async Task Two_acquires_never_share_an_id()
    {
        await using var rig = new MutexRig();

        var first = await rig.AcquireAsync("a");
        await first.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        var second = await rig.AcquireAsync("a");
        var third = await rig.AcquireAsync("b");

        new[] { first.Token, second.Token, third.Token }.Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task A_second_acquire_of_a_held_key_is_refused_and_leaves_the_first_alone()
    {
        await using var rig = new MutexRig();
        var first = await rig.AcquireAsync("k");

        var second = await rig.TryAcquireAsync("k");

        second.Should().BeNull("a held key answers taken: there is no re-entry");
        rig.Slots.Releases.Should().BeEmpty("a refusal holds nothing to release");
        (await first.IsValidAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_re_acquire_after_a_lapse_is_granted()
    {
        await using var rig = new MutexRig();
        rig.Slots.RenewScript = (_, _) => Task.FromResult(SlotRenewResult.Unknown);
        var first = await rig.AcquireAsync("k");

        await rig.AdvanceAsync(TimeSpan.FromMinutes(1));

        var second = await rig.TryAcquireAsync("k");
        second.Should().NotBeNull("the first slot's time to live passed without a renewal answered");
        await second!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        await first.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
    }

    [Fact]
    public async Task Not_serving_answers_taken()
    {
        await using var rig = new MutexRig();
        rig.Slots.NextAcquire = new SlotAcquireResult.NotServing();

        var mutex = await rig.TryAcquireAsync("k");

        mutex.Should().BeNull();
        rig.Slots.Releases.Should().BeEmpty();
        rig.Phase.Waiting.Should().Be(0, "no mutex exists to watch the phase");
    }

    [Fact]
    public async Task An_unknown_grant_answers_taken_and_releases_by_id()
    {
        await using var rig = new MutexRig();
        rig.Slots.NextAcquire = new SlotAcquireResult.Unknown();

        var mutex = await rig.TryAcquireAsync("k");

        mutex.Should().BeNull();
        var release = rig.Slots.Releases.Should().ContainSingle().Subject;
        release.Should().Be(new ReleaseCall("k", rig.Slots.Acquires.Single().Id, null), "the slot may exist, and only its id is known");
    }

    [Fact]
    public async Task A_failed_acquire_propagates_and_starts_nothing()
    {
        await using var rig = new MutexRig();
        rig.Slots.AcquireFailure = new InvalidOperationException("database down");

        var acquire = () => rig.TryAcquireAsync("k");

        await acquire.Should().ThrowAsync<InvalidOperationException>();
        await rig.AdvanceAsync(TimeSpan.FromSeconds(35));
        await rig.Slots.AssertNoRenewalAsync();
        rig.Phase.Waiting.Should().Be(0);
    }

    [Fact]
    public async Task An_empty_key_is_refused_before_any_call()
    {
        await using var rig = new MutexRig();

        var acquire = () => rig.TryAcquireAsync("");

        await acquire.Should().ThrowAsync<ArgumentException>();
        rig.Slots.Acquires.Should().BeEmpty();
    }

    [Fact]
    public async Task A_mutex_acquired_as_the_phase_leaves_serving_is_lost_at_once()
    {
        await using var rig = new MutexRig();
        rig.Slots.DuringAcquire = () => rig.Phase.Set(ReplicaPhase.Draining);

        var mutex = await rig.AcquireAsync("k");

        await MutexRig.LostAsync(mutex);
        (await mutex.IsValidAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_fence_and_readmission_during_the_acquire_loses_the_mutex()
    {
        await using var rig = new MutexRig();
        rig.Slots.DuringAcquire = () =>
        {
            rig.Phase.Set(ReplicaPhase.Fencing);
            rig.Phase.Set(ReplicaPhase.Fenced);
            rig.Phase.Set(ReplicaPhase.Serving);
        };

        var mutex = await rig.AcquireAsync("k");

        await MutexRig.LostAsync(mutex);
        (await mutex.IsValidAsync()).Should().BeFalse("a fence came after the serving check that granted it");
    }

    [Fact]
    public async Task A_phase_that_is_not_serving_answers_taken_without_a_round_trip()
    {
        await using var rig = new MutexRig(phase: ReplicaPhase.Fencing);

        var mutex = await rig.TryAcquireAsync("k");

        mutex.Should().BeNull();
        rig.Slots.Acquires.Should().BeEmpty();
        rig.Phase.Waiting.Should().Be(0);
    }

    [Theory]
    [InlineData("held")]
    [InlineData("not serving")]
    [InlineData("unknown")]
    [InlineData("error")]
    public async Task A_refusal_leaves_no_phase_wait_behind(string outcome)
    {
        await using var rig = new MutexRig();
        var holder = outcome == "held" ? await rig.AcquireAsync("k") : null;
        rig.Slots.NextAcquire = outcome switch
        {
            "not serving" => new SlotAcquireResult.NotServing(),
            "unknown" => new SlotAcquireResult.Unknown(),
            _ => null,
        };
        rig.Slots.AcquireFailure = outcome == "error" ? new InvalidOperationException("database down") : null;
        var before = rig.Phase.Waiting;

        var acquire = async () => await rig.TryAcquireAsync("k");
        if (outcome == "error")
        {
            await acquire.Should().ThrowAsync<InvalidOperationException>();
        }
        else
        {
            (await acquire()).Should().BeNull();
        }

        rig.Phase.Waiting.Should().Be(before, "the wait armed for the attempt is dropped when nothing is granted");
        holder?.Lost.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_mutex_that_fails_to_start_releases_its_slot_and_leaves_no_wait()
    {
        await using var rig = new MutexRig(time => new FailingTimers(time));

        var acquire = () => rig.TryAcquireAsync("k");

        await acquire.Should().ThrowAsync<InvalidOperationException>();
        rig.Slots.Releases.Should().ContainSingle().Which.Should().Be(new ReleaseCall("k", rig.Slots.Acquires.Single().Id, rig.Slots.Granted.Single()));
        rig.Slots.ValidRows("k").Should().Be(0, "no handle reached the caller, so the key is not held until its time to live");
        rig.Phase.Waiting.Should().Be(0);
    }
}
