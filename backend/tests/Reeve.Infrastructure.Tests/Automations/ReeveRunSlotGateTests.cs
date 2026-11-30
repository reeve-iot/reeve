using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class ReeveRunSlotGateTests : IAsyncDisposable
{
    private static readonly Guid Workflow = Guid.Parse("0f0f0f0f-0f0f-0f0f-0f0f-0f0f0f0f0f0f");
    private static readonly Guid Other = Guid.Parse("1e1e1e1e-1e1e-1e1e-1e1e-1e1e1e1e1e1e");

    private readonly MutexRig rig = new();
    private readonly List<ReeveRunSlotGate> gates = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var gate in gates)
        {
            await gate.DisposeAsync().AsTask().WaitAsync(MutexRig.Bound);
        }

        await rig.DisposeAsync();
    }

    private ReeveRunSlotGate Gate(FakePhase? phase = null)
    {
        phase ??= rig.Phase;
        var provider = new ClusterMutexProvider(
            rig.Slots, phase, rig.Clock, Microsoft.Extensions.Options.Options.Create(new ClusterOptions()),
            Microsoft.Extensions.Options.Options.Create(rig.Options), NullLogger<ClusterMutex>.Instance);
        var gate = new ReeveRunSlotGate(provider, phase, NullLogger<ReeveRunSlotGate>.Instance);
        gates.Add(gate);
        return gate;
    }

    private static string Token() => Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_place_is_asked_for_under_the_workflows_key_and_the_slot_token_with_the_limit_and_the_mutex_time_to_live()
    {
        var token = Token();

        (await Gate().TryAcquireAsync(Workflow, token, 3, default)).Should().BeTrue();

        rig.Slots.Acquires.Should().ContainSingle().Which.Should().Be(
            new AcquireCall($"workflow-run-slot:{Workflow:N}", token, 3, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task Two_gates_hold_at_most_the_limit_of_a_workflow_between_them_and_a_release_frees_one_place()
    {
        var first = Gate();
        var second = Gate(new FakePhase(ReplicaPhase.Serving));
        var a = Token();
        var b = Token();
        var c = Token();

        (await first.TryAcquireAsync(Workflow, a, 2, default)).Should().BeTrue();
        (await second.TryAcquireAsync(Workflow, b, 2, default)).Should().BeTrue();
        (await second.TryAcquireAsync(Workflow, c, 2, default)).Should().BeFalse("two places are held");
        (await first.TryAcquireAsync(Workflow, c, 2, default)).Should().BeFalse();

        await first.ReleaseAsync(Workflow, a);

        (await second.TryAcquireAsync(Workflow, c, 2, default)).Should().BeTrue("the release was awaited");
    }

    [Fact]
    public async Task Another_workflow_has_places_of_its_own()
    {
        var gate = Gate();

        (await gate.TryAcquireAsync(Workflow, Token(), 1, default)).Should().BeTrue();

        (await gate.TryAcquireAsync(Other, Token(), 1, default)).Should().BeTrue();
        (await gate.TryAcquireAsync(Workflow, Token(), 1, default)).Should().BeFalse();
    }

    [Fact]
    public async Task A_lowered_limit_refuses_new_places_and_keeps_the_held_ones_renewed()
    {
        var gate = Gate();
        var a = Token();
        var b = Token();
        await gate.TryAcquireAsync(Workflow, a, 2, default);
        await gate.TryAcquireAsync(Workflow, b, 2, default);

        (await gate.TryAcquireAsync(Workflow, Token(), 1, default)).Should().BeFalse("two are held and the limit is now one");

        await rig.TickAsync();
        (await gate.RenewAsync(Workflow, a, default)).Should().BeTrue();
        (await gate.RenewAsync(Workflow, b, default)).Should().BeTrue();
        rig.Slots.ValidRows($"workflow-run-slot:{Workflow:N}").Should().Be(2);
    }

    [Fact]
    public async Task The_heartbeats_renewal_is_a_local_read()
    {
        var gate = Gate();
        var token = Token();
        await gate.TryAcquireAsync(Workflow, token, 1, default);
        var calls = rig.Slots.Order.Count;

        for (var i = 0; i < 20; i++)
        {
            (await gate.RenewAsync(Workflow, token, default)).Should().BeTrue();
        }

        (await gate.RenewAsync(Workflow, Token(), default)).Should().BeFalse("nothing is held under that token");
        rig.Slots.Order.Count.Should().Be(calls, "the slot is renewed by its own loop, not by the heartbeat");
    }

    [Theory]
    [InlineData(ReplicaPhase.Fencing)]
    [InlineData(ReplicaPhase.Fenced)]
    [InlineData(ReplicaPhase.Draining)]
    public async Task The_heartbeats_renewal_answers_false_without_a_round_trip_once_the_replica_left_serving(ReplicaPhase phase)
    {
        var gate = Gate();
        var token = Token();
        await gate.TryAcquireAsync(Workflow, token, 1, default);
        var calls = rig.Slots.Order.Count;

        rig.Phase.Set(phase);

        (await gate.RenewAsync(Workflow, token, default)).Should().BeFalse();
        rig.Slots.Order.Count.Should().Be(calls);
    }

    [Fact]
    public async Task A_draining_holder_keeps_its_place_renewed_past_the_member_lease_and_a_peer_gets_it_only_after_the_release()
    {
        var holder = Gate();
        var peer = Gate(new FakePhase(ReplicaPhase.Serving));
        var token = Token();
        var key = $"workflow-run-slot:{Workflow:N}";
        await holder.TryAcquireAsync(Workflow, token, 1, default);

        rig.Phase.Set(ReplicaPhase.Draining);
        for (var i = 0; i < 9; i++)
        {
            await rig.TickAsync();
        }

        rig.Slots.ValidRows(key).Should().Be(1, "ninety seconds on, past any lease, the gate's own loop kept the place");
        (await peer.TryAcquireAsync(Workflow, Token(), 1, default)).Should().BeFalse("a peer waits for the holder's release");
        (await holder.RenewAsync(Workflow, token, default)).Should().BeFalse("the heartbeat ends the run");
        (await holder.TryAcquireAsync(Workflow, token, 1, default)).Should().BeFalse("the draining replica is refused a new place");

        var renewals = rig.Slots.Renews.Count;
        await rig.TickAsync();
        rig.Slots.Renews.Count.Should().BeGreaterThan(renewals, "the refused acquire kept the entry, which is still renewed");
        rig.Slots.ValidRows(key).Should().Be(1);

        await holder.ReleaseAsync(Workflow, token);

        rig.Slots.ValidRows(key).Should().Be(0);
        (await peer.TryAcquireAsync(Workflow, Token(), 1, default)).Should().BeTrue();
    }

    [Fact]
    public async Task A_renewal_answered_not_serving_ends_the_place_and_stops_the_loop()
    {
        var gate = Gate();
        var token = Token();
        rig.Slots.RenewScript = (_, _) => Task.FromResult(SlotRenewResult.NotServing);
        await gate.TryAcquireAsync(Workflow, token, 1, default);

        await rig.TickAsync();

        (await gate.RenewAsync(Workflow, token, default)).Should().BeFalse("a fenced member's renewal is refused");
        await rig.AdvanceAsync(TimeSpan.FromSeconds(10));
        await rig.Slots.AssertNoRenewalAsync();
    }

    [Fact]
    public async Task An_unknown_renewal_is_retried_and_the_place_is_lost_only_at_its_deadline()
    {
        var gate = Gate();
        var token = Token();
        rig.Slots.RenewScript = (_, _) => Task.FromResult(SlotRenewResult.Unknown);
        await gate.TryAcquireAsync(Workflow, token, 1, default);

        await rig.TickAsync();
        await rig.TickAsync();
        (await gate.RenewAsync(Workflow, token, default)).Should().BeTrue("twenty seconds in, inside the deadline");
        rig.Slots.Renews.Count.Should().Be(2, "the next interval asked again");

        await rig.TickAsync();

        (await gate.RenewAsync(Workflow, token, default)).Should().BeFalse("thirty seconds without an answer passes the deadline");
    }

    [Fact]
    public async Task A_lapsed_place_is_taken_again_when_there_is_room()
    {
        var gate = Gate();
        var token = Token();
        await gate.TryAcquireAsync(Workflow, token, 1, default);
        rig.Slots.RenewScript = (_, _) => throw new InvalidOperationException("database down");
        await rig.AdvanceAsync(TimeSpan.FromSeconds(31));
        (await gate.RenewAsync(Workflow, token, default)).Should().BeFalse("no renewal got through");
        rig.Slots.RenewScript = null;

        (await gate.TryAcquireAsync(Workflow, token, 1, default)).Should().BeTrue();

        rig.Slots.Order.Select(call => call.Kind).Should().EndWith(["release", "acquire"], "the lapsed slot is ended before a new one is asked for");
        (await gate.RenewAsync(Workflow, token, default)).Should().BeTrue();
        await rig.TickAsync();
        rig.Slots.ValidRows($"workflow-run-slot:{Workflow:N}").Should().Be(1);
    }

    [Fact]
    public async Task A_lapsed_place_is_not_taken_again_when_a_peer_took_the_room()
    {
        var gate = Gate();
        var peer = Gate(new FakePhase(ReplicaPhase.Serving));
        var token = Token();
        await gate.TryAcquireAsync(Workflow, token, 1, default);
        rig.Slots.RenewScript = (_, _) => throw new InvalidOperationException("database down");
        await rig.AdvanceAsync(TimeSpan.FromSeconds(31));
        rig.Slots.RenewScript = null;
        (await peer.TryAcquireAsync(Workflow, Token(), 1, default)).Should().BeTrue("the lapsed place counted for nothing");

        (await gate.RenewAsync(Workflow, token, default)).Should().BeFalse();
        (await gate.TryAcquireAsync(Workflow, token, 1, default)).Should().BeFalse("the run is over the budget it was admitted under");
        (await gate.RenewAsync(Workflow, token, default)).Should().BeFalse();
    }

    [Fact]
    public async Task A_repeated_acquire_of_a_valid_place_asks_the_database_nothing()
    {
        var gate = Gate();
        var token = Token();
        await gate.TryAcquireAsync(Workflow, token, 1, default);

        (await gate.TryAcquireAsync(Workflow, token, 1, default)).Should().BeTrue();

        rig.Slots.Acquires.Should().ContainSingle();
    }

    [Fact]
    public async Task A_full_key_and_a_replica_that_is_not_serving_both_refuse_without_an_exception()
    {
        var gate = Gate();
        await gate.TryAcquireAsync(Workflow, Token(), 1, default);
        (await gate.TryAcquireAsync(Workflow, Token(), 1, default)).Should().BeFalse();

        rig.Slots.NextAcquire = new SlotAcquireResult.NotServing();
        (await gate.TryAcquireAsync(Other, Token(), 1, default)).Should().BeFalse();

        rig.Phase.Set(ReplicaPhase.Fenced);
        (await gate.TryAcquireAsync(Other, Token(), 1, default)).Should().BeFalse();
    }

    [Fact]
    public async Task An_unknown_acquire_is_asked_again_with_the_same_id_and_a_grant_is_held()
    {
        var gate = Gate();
        var token = Token();
        rig.Slots.AcquireAnswers.Enqueue(new SlotAcquireResult.Unknown());

        (await gate.TryAcquireAsync(Workflow, token, 1, default)).Should().BeTrue();

        rig.Slots.Acquires.Should().HaveCount(2).And.OnlyContain(call => call.Id == token);
        (await gate.RenewAsync(Workflow, token, default)).Should().BeTrue();
    }

    [Fact]
    public async Task A_place_not_answered_twice_admits_the_run_without_holding_one_and_ends_what_may_exist()
    {
        var gate = Gate();
        var token = Token();
        rig.Slots.AcquireAnswers.Enqueue(new SlotAcquireResult.Unknown());
        rig.Slots.AcquireAnswers.Enqueue(new SlotAcquireResult.Unknown());

        (await gate.TryAcquireAsync(Workflow, token, 1, default)).Should().BeTrue("degrade open: the in-process permit is the budget");

        (await gate.RenewAsync(Workflow, token, default)).Should().BeFalse("nothing is held, so the heartbeat asks again");
        rig.Slots.Releases.Should().HaveCount(2).And.OnlyContain(call => call.Id == token && call.Token == null);
    }

    [Fact]
    public async Task A_database_error_admits_the_run_and_a_cancelled_acquire_throws()
    {
        var gate = Gate();
        rig.Slots.AcquireFailure = new InvalidOperationException("database down");

        (await gate.TryAcquireAsync(Workflow, Token(), 1, default)).Should().BeTrue();

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        rig.Slots.AcquireFailure = new OperationCanceledException(cancelled.Token);
        var act = () => gate.TryAcquireAsync(Workflow, Token(), 1, cancelled.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_release_ends_the_renewal_is_repeatable_and_survives_a_failing_database()
    {
        var gate = Gate();
        var token = Token();
        await gate.TryAcquireAsync(Workflow, token, 1, default);

        await gate.ReleaseAsync(Workflow, token);
        await gate.ReleaseAsync(Workflow, token);
        await gate.ReleaseAsync(Workflow, Token());

        rig.Slots.Releases.Should().ContainSingle();
        (await gate.RenewAsync(Workflow, token, default)).Should().BeFalse();
        await rig.AdvanceAsync(TimeSpan.FromSeconds(10));
        await rig.Slots.AssertNoRenewalAsync();

        var failing = Token();
        await gate.TryAcquireAsync(Workflow, failing, 1, default);
        rig.Slots.ReleaseScript = _ => throw new InvalidOperationException("database down");
        await gate.ReleaseAsync(Workflow, failing);
    }

    [Fact]
    public async Task An_acquire_waits_for_a_release_the_caller_did_not_wait_for()
    {
        var gate = Gate();
        var first = Token();
        await gate.TryAcquireAsync(Workflow, first, 1, default);
        var releaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMayEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Slots.ReleaseScript = async _ =>
        {
            releaseStarted.SetResult();
            await releaseMayEnd.Task;
            return true;
        };

        _ = gate.ReleaseAsync(Workflow, first);
        await releaseStarted.Task.WaitAsync(MutexRig.Bound);
        var queued = gate.TryAcquireAsync(Workflow, Token(), 1, default);

        queued.IsCompleted.Should().BeFalse("the coordinator frees the next run's permit as soon as it has started the release");
        rig.Slots.Acquires.Should().ContainSingle("the queued run has asked the database for nothing yet");

        releaseMayEnd.SetResult();
        await queued.WaitAsync(MutexRig.Bound);
        rig.Slots.Order.Select(call => call.Kind).Should().EndWith(["release", "acquire"]);
    }

    [Fact]
    public async Task Disposing_the_gate_releases_every_place_it_holds()
    {
        var gate = Gate();
        await gate.TryAcquireAsync(Workflow, Token(), 2, default);
        await gate.TryAcquireAsync(Workflow, Token(), 2, default);

        await gate.DisposeAsync();

        rig.Slots.ValidRows($"workflow-run-slot:{Workflow:N}").Should().Be(0);
    }
}
