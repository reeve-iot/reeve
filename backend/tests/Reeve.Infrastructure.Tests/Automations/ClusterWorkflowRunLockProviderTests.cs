using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Plugins;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class ClusterWorkflowRunLockProviderTests
{
    private const string Key = "WorkflowRunBudget_0f0f0f0f0f0f0f0f0f0f0f0f0f0f0f0f";

    private static ClusterWorkflowRunLockProvider Over(MutexRig rig) => new(rig.Provider);

    [Fact]
    public async Task A_held_key_answers_taken_on_the_same_replica_and_leaves_the_holder_valid()
    {
        await using var rig = new MutexRig();
        var provider = Over(rig);
        await using var held = await provider.TryAcquireAsync(Key);

        var second = await provider.TryAcquireAsync(Key).WaitAsync(MutexRig.Bound);

        held.Should().NotBeNull();
        second.Should().BeNull("there is no re-entry: the coordinator reads null as another run holding the budget");
        (await held!.IsValidAsync()).Should().BeTrue();
    }

    [Theory]
    [InlineData(ReplicaPhase.Starting)]
    [InlineData(ReplicaPhase.Loading)]
    [InlineData(ReplicaPhase.Fencing)]
    [InlineData(ReplicaPhase.Fenced)]
    [InlineData(ReplicaPhase.Draining)]
    public async Task A_replica_that_is_not_serving_answers_taken_and_never_throws(ReplicaPhase phase)
    {
        await using var rig = new MutexRig(phase: phase);

        var answer = await Over(rig).TryAcquireAsync(Key).WaitAsync(MutexRig.Bound);

        answer.Should().BeNull();
        rig.Slots.Acquires.Should().BeEmpty("a replica that does not serve asks the database for nothing");
    }

    [Fact]
    public async Task The_slot_tables_own_not_serving_answer_is_taken_too()
    {
        await using var rig = new MutexRig();
        rig.Slots.NextAcquire = new SlotAcquireResult.NotServing();

        var answer = await Over(rig).TryAcquireAsync(Key).WaitAsync(MutexRig.Bound);

        answer.Should().BeNull("the phase moved between the library's check and the call");
    }

    [Fact]
    public async Task A_released_key_is_taken_again_on_the_same_replica()
    {
        await using var rig = new MutexRig();
        var provider = Over(rig);
        var first = await provider.TryAcquireAsync(Key);

        await first!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        await using var again = await provider.TryAcquireAsync(Key).WaitAsync(MutexRig.Bound);

        again.Should().NotBeNull("the release was awaited, so the next run of a Single workflow here is not skipped");
        (await again!.IsValidAsync()).Should().BeTrue();
        (await first.IsValidAsync()).Should().BeFalse("the released lock is not the new one");
    }

    [Fact]
    public async Task Disposing_a_lock_twice_releases_once()
    {
        await using var rig = new MutexRig();
        var held = await Over(rig).TryAcquireAsync(Key);

        await held!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        await held.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);

        rig.Slots.Releases.Should().ContainSingle();
    }

    [Fact]
    public async Task A_readmitted_holders_heartbeat_reacquire_is_taken_until_it_disposes()
    {
        await using var rig = new MutexRig();
        var provider = Over(rig);
        var held = await provider.TryAcquireAsync(Key);
        var call = rig.Slots.Acquires.Single();

        await FenceAndReadmitAsync(rig, held!, call);

        (await provider.TryAcquireAsync(Key).WaitAsync(MutexRig.Bound)).Should().BeNull(
            "the old slot no longer counts and the key is free, yet the heartbeat's re-acquire must end the run, not resume it");
        (await provider.TryAcquireAsync(Key).WaitAsync(MutexRig.Bound)).Should().BeNull("a refusal leaves the old lock the one remembered");

        await held!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        await using var next = await provider.TryAcquireAsync(Key).WaitAsync(MutexRig.Bound);
        next.Should().NotBeNull("once the ended run released, the next run here is not skipped");
        (await next!.IsValidAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_readmitted_holders_reacquire_is_taken_whether_or_not_a_peer_holds_the_key()
    {
        await using var rig = new MutexRig();
        var peer = Peer(rig, ReplicaPhase.Serving);
        var held = await Over(rig).TryAcquireAsync(Key);
        await FenceAndReadmitAsync(rig, held!, rig.Slots.Acquires.Single());
        await using var onPeer = await peer.TryAcquireAsync(Key).WaitAsync(MutexRig.Bound);

        var answer = await Over(rig).TryAcquireAsync(Key).WaitAsync(MutexRig.Bound);

        onPeer.Should().NotBeNull();
        answer.Should().BeNull("the run is over the budget it was admitted under: the heartbeat ends it");
        await held!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        (await Over(rig).TryAcquireAsync(Key).WaitAsync(MutexRig.Bound)).Should().BeNull("the peer still holds it");
    }

    [Fact]
    public async Task Concurrent_acquires_of_one_key_grant_one_lock()
    {
        await using var rig = new MutexRig();
        var provider = Over(rig);

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => provider.TryAcquireAsync(Key))))
            .WaitAsync(MutexRig.Bound);

        answers.Count(answer => answer is not null).Should().Be(1);
        foreach (var answer in answers.OfType<IWorkflowRunLock>())
        {
            await answer.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_refused_acquire_leaves_nothing_remembered()
    {
        await using var rig = new MutexRig();
        var provider = Over(rig);
        rig.Phase.Set(ReplicaPhase.Fenced);
        (await provider.TryAcquireAsync(Key).WaitAsync(MutexRig.Bound)).Should().BeNull();
        rig.Phase.Set(ReplicaPhase.Serving);
        rig.Slots.AcquireFailure = new InvalidOperationException("the database");
        await provider.Invoking(p => p.TryAcquireAsync(Key)).Should().ThrowAsync<InvalidOperationException>();
        rig.Slots.AcquireFailure = null;

        await using var granted = await provider.TryAcquireAsync(Key).WaitAsync(MutexRig.Bound);

        granted.Should().NotBeNull("neither the refusal nor the fault held the key");
    }

    private static async Task FenceAndReadmitAsync(MutexRig rig, IWorkflowRunLock held, AcquireCall call)
    {
        rig.Phase.Set(ReplicaPhase.Fencing);
        await WaitUntilInvalidAsync(held);
        await rig.Slots.ReleaseAsync(call.Key, call.Id, null);
        rig.Phase.Set(ReplicaPhase.Fenced);
        rig.Phase.Set(ReplicaPhase.Serving);
        (await held.IsValidAsync()).Should().BeFalse("the old tenure stays over after readmission");
    }

    [Fact]
    public async Task Validity_follows_the_mutex_through_a_drain()
    {
        await using var rig = new MutexRig();
        var held = await Over(rig).TryAcquireAsync(Key);
        (await held!.IsValidAsync()).Should().BeTrue();

        rig.Phase.Set(ReplicaPhase.Draining);

        await WaitUntilInvalidAsync(held);
        (await Over(rig).TryAcquireAsync(Key).WaitAsync(MutexRig.Bound)).Should().BeNull(
            "the heartbeat's re-acquire on a draining replica is answered taken, which ends the run at that beat");
    }

    [Fact]
    public async Task A_readmitted_holders_old_lock_stays_invalid()
    {
        await using var rig = new MutexRig();
        var held = await Over(rig).TryAcquireAsync(Key);

        rig.Phase.Set(ReplicaPhase.Fencing);
        await WaitUntilInvalidAsync(held!);
        rig.Phase.Set(ReplicaPhase.Fenced);
        rig.Phase.Set(ReplicaPhase.Serving);
        await rig.TickAsync();

        (await held!.IsValidAsync()).Should().BeFalse("the phase is back and no renewal failed, yet the old tenure is over");
    }

    [Fact]
    public async Task A_lock_whose_deadline_passed_without_a_renewal_reads_invalid()
    {
        await using var rig = new MutexRig();
        rig.Slots.RenewScript = (_, _) => Task.FromResult(SlotRenewResult.Unknown);
        var held = await Over(rig).TryAcquireAsync(Key);

        await rig.AdvanceAsync(TimeSpan.FromMinutes(2));

        await WaitUntilInvalidAsync(held!);
    }

    [Fact]
    public async Task A_draining_holder_keeps_the_key_until_it_releases_and_a_peer_takes_it_only_after()
    {
        await using var rig = new MutexRig();
        var peer = Peer(rig, ReplicaPhase.Serving);
        var held = await Over(rig).TryAcquireAsync(Key);

        rig.Phase.Set(ReplicaPhase.Draining);
        await WaitUntilInvalidAsync(held!);
        await rig.TickAsync();

        (await peer.TryAcquireAsync(Key).WaitAsync(MutexRig.Bound)).Should().BeNull("the slot stays held until its holder releases it");
        await held!.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        await using var onPeer = await peer.TryAcquireAsync(Key).WaitAsync(MutexRig.Bound);
        onPeer.Should().NotBeNull("the run ended and released, so the overlap is zero");
    }

    [Fact]
    public async Task The_leader_gate_derived_from_it_runs_the_sweep_on_one_replica_at_a_time()
    {
        await using var rig = new MutexRig();
        var onA = new LockedLeaderGate(Over(rig));
        var onB = new LockedLeaderGate(new ClusterWorkflowRunLockProvider(Peer(rig, ReplicaPhase.Serving)));
        var ranOnB = false;

        await onA.RunUnderLeaderAsync("WorkflowVersionRetention_Leader", async _ =>
        {
            await onB.RunUnderLeaderAsync("WorkflowVersionRetention_Leader", _ =>
            {
                ranOnB = true;
                return Task.CompletedTask;
            }, CancellationToken.None);
        }, CancellationToken.None).WaitAsync(MutexRig.Bound);

        ranOnB.Should().BeFalse("the other replica skips the tick while the leader sweeps");
        var next = false;
        await onB.RunUnderLeaderAsync("WorkflowVersionRetention_Leader", _ =>
        {
            next = true;
            return Task.CompletedTask;
        }, CancellationToken.None).WaitAsync(MutexRig.Bound);
        next.Should().BeTrue("the leader released after its sweep, so the next tick has a leader");
    }

    [Fact]
    public async Task A_leader_lock_lost_during_a_sweep_leads_again_on_the_next_tick()
    {
        await using var rig = new MutexRig();
        var gate = new LockedLeaderGate(Over(rig));
        var sweeps = 0;

        await gate.RunUnderLeaderAsync("WorkflowVersionRetention_Leader", async _ =>
        {
            sweeps++;
            rig.Phase.Set(ReplicaPhase.Fencing);
            await rig.Slots.ReleaseAsync("WorkflowVersionRetention_Leader", rig.Slots.Acquires.Single().Id, null, TestContext.Current.CancellationToken);
            rig.Phase.Set(ReplicaPhase.Fenced);
            rig.Phase.Set(ReplicaPhase.Serving);
        }, CancellationToken.None).WaitAsync(MutexRig.Bound);
        await gate.RunUnderLeaderAsync("WorkflowVersionRetention_Leader", _ =>
        {
            sweeps++;
            return Task.CompletedTask;
        }, CancellationToken.None).WaitAsync(MutexRig.Bound);

        sweeps.Should().Be(2, "the gate disposes its lost lock when the sweep ends, so the next tick elects again");
    }

    [Theory]
    [InlineData(ReplicaPhase.Fenced)]
    [InlineData(ReplicaPhase.Draining)]
    public async Task The_leader_gate_skips_the_tick_on_a_replica_that_is_not_serving(ReplicaPhase phase)
    {
        await using var rig = new MutexRig(phase: phase);
        var gate = new LockedLeaderGate(Over(rig));
        var ran = false;

        await gate.RunUnderLeaderAsync("WorkflowExecutionHistoryRetention_Leader", _ =>
        {
            ran = true;
            return Task.CompletedTask;
        }, CancellationToken.None).WaitAsync(MutexRig.Bound);

        ran.Should().BeFalse("a replica that is not serving leads no sweep");
    }

    private static IClusterMutexProvider Peer(MutexRig rig, ReplicaPhase phase) => new ClusterMutexProvider(
        rig.Slots, new FakePhase(phase), rig.Clock, Options.Create(new ClusterOptions()), Options.Create(rig.Options),
        NullLogger<ClusterMutex>.Instance);

    private static Task WaitUntilInvalidAsync(IWorkflowRunLock held) =>
        Spin.UntilAsync(() => !held.IsValidAsync().GetAwaiter().GetResult(), MutexRig.Bound);
}
