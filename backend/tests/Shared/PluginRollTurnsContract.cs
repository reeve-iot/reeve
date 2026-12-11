using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;

namespace Reeve.Tests.Shared;

public abstract class PluginRollTurnsContract
{
    protected static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    protected static readonly TimeSpan Budget = TimeSpan.FromSeconds(300);
    protected static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan Past = TimeSpan.FromSeconds(1);

    protected const string Type = "roll-plugin";
    protected const string V = "2.0.0";

    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly CancellationToken _ct = CancellationToken.None;

    protected abstract IPluginRollTurns Turns { get; }

    protected abstract Task AgeAsync(string type, TimeSpan by);

    protected abstract Task PlantFaultWithoutSequenceAsync(string type, string key);

    [Fact]
    public async Task A_missing_row_is_created_for_this_intent()
    {
        (await Turns.ReadAsync(Type, _ct)).Should().BeNull();

        (await Turns.AdoptAsync(Type, _a, V, null, _ct)).Should().BeTrue();

        var row = await RowAsync();
        row.IntentId.Should().Be(_a);
        row.TargetVersion.Should().Be(V);
        row.Released.Should().BeTrue("a new row has no turn running, so the first claim can take it");
        row.Live.Should().BeFalse();
        row.Halted.Should().BeFalse();
        row.ReplicaId.Should().BeNull();
        row.Age.Should().BeNull();
        (await Turns.ClaimAsync(Type, _a, V, "r1", Guid.NewGuid(), _ct)).Should().BeTrue();
    }

    [Fact]
    public async Task A_type_id_is_compared_exactly_at_the_port()
    {
        (await Turns.AdoptAsync(Type, _a, V, null, _ct)).Should().BeTrue();

        (await Turns.ReadAsync("Roll-Plugin", _ct)).Should().BeNull();
        (await Turns.ReadAsync(" roll-plugin ", _ct)).Should().BeNull();
        (await Turns.ClaimAsync("ROLL-PLUGIN", _a, V, "r1", Guid.NewGuid(), _ct)).Should().BeFalse();
        (await Turns.ReadAsync(Type, _ct))!.IntentId.Should().Be(_a);
        (await Turns.ClaimAsync(Type, _a, V, "r1", Guid.NewGuid(), _ct)).Should().BeTrue();
    }

    [Fact]
    public async Task Another_intents_released_row_is_adopted_with_its_turn_halt_halt_id_faults_acknowledgements_reason_retry_and_give_up_cleared()
    {
        var halt = await FailedTurnAsync(_a);
        await Turns.RecordFaultsAsync(Type, _a, halt, Faults(("k1", Fault(4))), Guid.NewGuid(), "r2 failed", "r2", _ct);
        var shown = (await RowAsync()).ShownHaltId!.Value;
        (await Turns.RetryAsync(Type, _a, shown, "alice", _ct)).Should().BeTrue();
        var interrupted = await ClaimAsync(_a, "r1");
        await Turns.ReleaseAsync(Type, _a, interrupted, "r1", TurnOutcome.Interrupted, "stopping", Guid.NewGuid(), _ct);
        var turn = await ClaimAsync(_a, "r1");
        var halt2 = Guid.NewGuid();
        await Turns.ReleaseAsync(Type, _a, turn, "r1", TurnOutcome.Failed, "boom again", halt2, _ct);
        await Turns.RecordFaultsAsync(Type, _a, halt2, Faults(("k2", Fault(9))), Guid.NewGuid(), "r3 failed", "r3", _ct);
        (await Turns.GiveUpAsync(Type, _a, "bob", _ct)).Should().BeTrue();
        var before = await RowAsync();
        before.Acknowledged.Should().ContainKey("k1");

        (await Turns.AdoptAsync(Type, _b, "3.0.0", _a, _ct)).Should().BeTrue();

        var row = await RowAsync();
        row.IntentId.Should().Be(_b);
        row.TargetVersion.Should().Be("3.0.0");
        row.TurnId.Should().NotBe(before.TurnId);
        row.ReplicaId.Should().BeNull();
        row.Age.Should().BeNull();
        row.Released.Should().BeTrue();
        row.Outcome.Should().BeNull();
        row.OutcomeReason.Should().BeNull();
        row.Halted.Should().BeFalse();
        row.HaltId.Should().BeNull();
        row.ShownHaltId.Should().BeNull();
        row.HaltedReason.Should().BeNull();
        row.HaltedFaults.Should().BeEmpty();
        row.Acknowledged.Should().BeEmpty();
        row.RetriedAtUtc.Should().BeNull();
        row.GivenUp.Should().BeFalse();
        row.GivenUpBy.Should().BeNull();
        row.GivenUpAtUtc.Should().BeNull();

        var first = await ClaimAsync(_b, "r1", "3.0.0");
        await Turns.ReleaseAsync(Type, _b, first, "r1", TurnOutcome.Interrupted, "stopping", Guid.NewGuid(), _ct);
        (await RowAsync()).Halted.Should().BeFalse("the adoption resets the interrupted count, so B's first is its first");
    }

    [Fact]
    public async Task Another_intents_live_row_is_not_adopted()
    {
        var turn = await ClaimAsync(_a, "r1");

        (await Turns.AdoptAsync(Type, _b, "3.0.0", _a, _ct)).Should().BeFalse();

        var row = await RowAsync();
        row.IntentId.Should().Be(_a);
        row.TurnId.Should().Be(turn);
        row.Live.Should().BeTrue();
    }

    [Fact]
    public async Task Another_intents_expired_unreleased_row_is_not_adopted_before_the_fence_bound_and_is_after()
    {
        var turn = await ClaimAsync(_a, "r1");
        await AgeAsync(Type, Lease + Past);

        (await Turns.AdoptAsync(Type, _b, "3.0.0", _a, _ct)).Should().BeFalse("a fence its holder raised may still stand");
        (await RowAsync()).TurnId.Should().Be(turn);

        await AgeAsync(Type, MaxHold);

        (await Turns.AdoptAsync(Type, _b, "3.0.0", _a, _ct)).Should().BeTrue();
        (await RowAsync()).IntentId.Should().Be(_b);
    }

    [Fact]
    public async Task This_intents_row_is_left_alone()
    {
        var turn = await ClaimAsync(_a, "r1");

        (await Turns.AdoptAsync(Type, _a, V, _a, _ct)).Should().BeTrue("the row is already this intent's");

        var row = await RowAsync();
        row.TurnId.Should().Be(turn);
        row.Live.Should().BeTrue();
        row.ReplicaId.Should().Be("r1");
    }

    [Fact]
    public async Task The_adoption_is_compare_and_set_against_the_owner_checked()
    {
        var c = Guid.NewGuid();
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        (await Turns.AdoptAsync(Type, _b, "3.0.0", _a, _ct)).Should().BeTrue();

        (await Turns.AdoptAsync(Type, c, "4.0.0", _a, _ct)).Should().BeFalse("the owner moved to B after C checked A");

        var row = await RowAsync();
        row.IntentId.Should().Be(_b);
        row.TargetVersion.Should().Be("3.0.0");
    }

    [Fact]
    public async Task Two_first_adoptions_create_one_row_and_the_loser_changes_nothing()
    {
        (await Turns.AdoptAsync(Type, _a, V, null, _ct)).Should().BeTrue();
        var created = await RowAsync();

        (await Turns.AdoptAsync(Type, _b, "3.0.0", null, _ct)).Should().BeFalse();

        var row = await RowAsync();
        row.IntentId.Should().Be(_a);
        row.TurnId.Should().Be(created.TurnId);
        row.TargetVersion.Should().Be(V);
    }

    [Fact]
    public async Task Only_this_intents_released_unhalted_row_at_this_target_is_claimed()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        var turn = Guid.NewGuid();

        (await Turns.ClaimAsync(Type, _a, V, "r1", turn, _ct)).Should().BeTrue();

        var row = await RowAsync();
        row.TurnId.Should().Be(turn);
        row.ReplicaId.Should().Be("r1");
        row.Live.Should().BeTrue();
        row.Released.Should().BeFalse();
        row.Halted.Should().BeFalse();
        row.Age.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero).And.BeLessThan(Lease);
        row.ExpiresAtUtc.Should().NotBeNull();
    }

    public enum OtherRowState { Released, Live, Halted, GivenUp }

    [Theory]
    [InlineData(OtherRowState.Released)]
    [InlineData(OtherRowState.Live)]
    [InlineData(OtherRowState.Halted)]
    [InlineData(OtherRowState.GivenUp)]
    public async Task Another_intents_row_is_never_claimed_in_any_state(OtherRowState state)
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        switch (state)
        {
            case OtherRowState.Live:
                await ClaimAsync(_a, "r1");
                break;
            case OtherRowState.Halted:
                await FailedTurnAsync(_a);
                break;
            case OtherRowState.GivenUp:
                await Turns.GiveUpAsync(Type, _a, "bob", _ct);
                break;
        }

        var before = await RowAsync();

        (await Turns.ClaimAsync(Type, _b, V, "r2", Guid.NewGuid(), _ct)).Should().BeFalse();

        var row = await RowAsync();
        row.IntentId.Should().Be(_a);
        row.TurnId.Should().Be(before.TurnId);
        row.ReplicaId.Should().Be(before.ReplicaId);
    }

    [Fact]
    public async Task A_halted_row_is_not_claimed()
    {
        var halt = await FailedTurnAsync(_a);
        var turn = (await RowAsync()).TurnId;

        (await Turns.ClaimAsync(Type, _a, V, "r2", Guid.NewGuid(), _ct)).Should().BeFalse();

        var row = await RowAsync();
        row.TurnId.Should().Be(turn);
        row.HaltId.Should().Be(halt);
    }

    [Fact]
    public async Task A_row_halted_by_faults_alone_is_not_claimed()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(1))), Guid.NewGuid(), "r2 failed", "r2", _ct);

        (await Turns.ClaimAsync(Type, _a, V, "r1", Guid.NewGuid(), _ct)).Should().BeFalse();
    }

    [Fact]
    public async Task A_given_up_row_is_not_claimed()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        await Turns.GiveUpAsync(Type, _a, "bob", _ct);

        (await Turns.ClaimAsync(Type, _a, V, "r1", Guid.NewGuid(), _ct)).Should().BeFalse();

        (await RowAsync()).ReplicaId.Should().BeNull();
    }

    [Fact]
    public async Task An_unreleased_row_is_not_claimed()
    {
        var first = await ClaimAsync(_a, "r1");

        (await Turns.ClaimAsync(Type, _a, V, "r2", Guid.NewGuid(), _ct)).Should().BeFalse();

        var row = await RowAsync();
        row.TurnId.Should().Be(first);
        row.ReplicaId.Should().Be("r1");
    }

    [Fact]
    public async Task A_claim_at_another_target_is_not_claimed()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);

        (await Turns.ClaimAsync(Type, _a, "9.9.9", "r1", Guid.NewGuid(), _ct)).Should().BeFalse();

        (await RowAsync()).ReplicaId.Should().BeNull();
    }

    [Fact]
    public async Task A_live_turn_renews()
    {
        var turn = await ClaimAsync(_a, "r1");
        await AgeAsync(Type, TimeSpan.FromSeconds(20));

        (await Turns.RenewAsync(Type, _a, turn, _ct)).Should().Be(RenewResult.Renewed);

        await AgeAsync(Type, TimeSpan.FromSeconds(20));
        (await RowAsync()).Live.Should().BeTrue("the renewal moved the expiry a lease past the renewal, not the claim");
    }

    [Fact]
    public async Task A_renewal_of_another_turn_or_intent_is_lease_lost()
    {
        var turn = await ClaimAsync(_a, "r1");

        (await Turns.RenewAsync(Type, _a, Guid.NewGuid(), _ct)).Should().Be(RenewResult.LeaseLost);
        (await Turns.RenewAsync(Type, _b, turn, _ct)).Should().Be(RenewResult.LeaseLost);
    }

    [Fact]
    public async Task A_renewal_after_the_lease_expired_is_lease_lost()
    {
        var turn = await ClaimAsync(_a, "r1");
        await AgeAsync(Type, Lease + Past);

        (await Turns.RenewAsync(Type, _a, turn, _ct)).Should().Be(RenewResult.LeaseLost);

        (await RowAsync()).Live.Should().BeFalse();
    }

    [Fact]
    public async Task A_renewal_after_release_is_lease_lost()
    {
        var turn = await ClaimAsync(_a, "r1");
        await Turns.ReleaseAsync(Type, _a, turn, "r1", TurnOutcome.Succeeded, "ok", Guid.NewGuid(), _ct);

        (await Turns.RenewAsync(Type, _a, turn, _ct)).Should().Be(RenewResult.LeaseLost);

        (await RowAsync()).Live.Should().BeFalse();
    }

    [Fact]
    public async Task A_renewal_once_the_claim_is_turn_budget_old_is_budget_spent()
    {
        var turn = await ClaimAsync(_a, "r1");
        var step = TimeSpan.FromSeconds(20);
        for (var elapsed = step; elapsed < Budget; elapsed += step)
        {
            await AgeAsync(Type, step);
            (await Turns.RenewAsync(Type, _a, turn, _ct)).Should().Be(RenewResult.Renewed, "at {0} the turn is inside its budget", elapsed);
        }

        await AgeAsync(Type, step);

        (await RowAsync()).Live.Should().BeTrue("the last renewal left the lease running");
        (await Turns.RenewAsync(Type, _a, turn, _ct)).Should().Be(RenewResult.BudgetSpent);
    }

    [Fact]
    public async Task A_release_matches_only_this_intent_and_turn()
    {
        var turn = await ClaimAsync(_a, "r1");

        (await Turns.ReleaseAsync(Type, _a, Guid.NewGuid(), "r1", TurnOutcome.Succeeded, "ok", Guid.NewGuid(), _ct)).Should().BeFalse();
        (await Turns.ReleaseAsync(Type, _b, turn, "r1", TurnOutcome.Succeeded, "ok", Guid.NewGuid(), _ct)).Should().BeFalse();
        (await RowAsync()).Live.Should().BeTrue();

        (await Turns.ReleaseAsync(Type, _a, turn, "r1", TurnOutcome.Succeeded, "ok", Guid.NewGuid(), _ct)).Should().BeTrue();
        (await Turns.ReleaseAsync(Type, _a, turn, "r1", TurnOutcome.Failed, "late", Guid.NewGuid(), _ct))
            .Should().BeFalse("a released turn is not released again");
        (await RowAsync()).Outcome.Should().Be("succeeded");
    }

    [Fact]
    public async Task A_release_records_its_outcome_and_reason()
    {
        var turn = await ClaimAsync(_a, "r1");

        (await Turns.ReleaseAsync(Type, _a, turn, "r1", TurnOutcome.Succeeded, "loaded at 2.0.0", Guid.NewGuid(), _ct)).Should().BeTrue();

        var row = await RowAsync();
        row.Released.Should().BeTrue();
        row.Live.Should().BeFalse();
        row.Outcome.Should().Be(TurnOutcomeFunction.Wire(TurnOutcome.Succeeded));
        row.OutcomeReason.Should().Be("loaded at 2.0.0");
        row.Halted.Should().BeFalse();
        row.HaltId.Should().BeNull();
        (await Turns.ClaimAsync(Type, _a, V, "r2", Guid.NewGuid(), _ct)).Should().BeTrue("a released, unhalted row is the next turn's");
    }

    [Fact]
    public async Task A_failed_release_records_a_halt_with_a_new_halt_id()
    {
        var turn = await ClaimAsync(_a, "r1");
        var halt = Guid.NewGuid();

        await Turns.ReleaseAsync(Type, _a, turn, "r1", TurnOutcome.Failed, "instance x did not start", halt, _ct);

        var row = await RowAsync();
        row.Halted.Should().BeTrue();
        row.HaltId.Should().Be(halt);
        row.ShownHaltId.Should().Be(halt);
        row.HaltedReason.Should().Be("instance x did not start");
        row.HaltedReplicaId.Should().Be("r1");
        row.Outcome.Should().Be(TurnOutcomeFunction.Wire(TurnOutcome.Failed));
    }

    [Fact]
    public async Task A_first_interrupted_release_records_no_halt_and_counts_it()
    {
        var turn = await ClaimAsync(_a, "r1");

        await Turns.ReleaseAsync(Type, _a, turn, "r1", TurnOutcome.Interrupted, "stopping", Guid.NewGuid(), _ct);

        var row = await RowAsync();
        row.Halted.Should().BeFalse();
        row.HaltId.Should().BeNull();
        row.Outcome.Should().Be(TurnOutcomeFunction.Wire(TurnOutcome.Interrupted));
    }

    [Fact]
    public async Task A_second_interrupted_release_halts_naming_two_stopping_turns()
    {
        var first = await ClaimAsync(_a, "r1");
        await Turns.ReleaseAsync(Type, _a, first, "r1", TurnOutcome.Interrupted, "stopping", Guid.NewGuid(), _ct);
        var second = await ClaimAsync(_a, "r2");
        var halt = Guid.NewGuid();

        await Turns.ReleaseAsync(Type, _a, second, "r2", TurnOutcome.Interrupted, "stopping", halt, _ct);

        var row = await RowAsync();
        row.Halted.Should().BeTrue();
        row.HaltId.Should().Be(halt);
        row.HaltedReplicaId.Should().Be("r2");
        row.HaltedReason.Should().Contain("two turns");
    }

    [Theory]
    [InlineData(TurnOutcome.Succeeded)]
    [InlineData(TurnOutcome.Failed)]
    [InlineData(TurnOutcome.Interrupted)]
    [InlineData(TurnOutcome.DidNotRun)]
    public async Task A_release_after_the_lease_expired_records_a_halt_whatever_its_outcome(TurnOutcome outcome)
    {
        var turn = await ClaimAsync(_a, "r1");
        await AgeAsync(Type, Lease + Past);
        var halt = Guid.NewGuid();

        (await Turns.ReleaseAsync(Type, _a, turn, "r1", outcome, "the turn's reason", halt, _ct)).Should().BeTrue();

        var row = await RowAsync();
        row.Released.Should().BeTrue();
        row.Halted.Should().BeTrue();
        row.HaltId.Should().Be(halt);
        row.HaltedReplicaId.Should().Be("r1");
        row.HaltedReason.Should().Contain(outcome == TurnOutcome.Failed ? "the turn's reason" : TurnOutcomeFunction.Wire(outcome));
    }

    [Fact]
    public async Task A_release_keeps_a_halt_the_stage_wrote_while_the_turn_ran()
    {
        var turn = await ClaimAsync(_a, "r1");
        var written = await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(3))), Guid.NewGuid(), "r2 failed at 2.0.0", "r2", _ct);
        var turnHalt = Guid.NewGuid();

        await Turns.ReleaseAsync(Type, _a, turn, "r1", TurnOutcome.Failed, "instance x did not start", turnHalt, _ct);

        var row = await RowAsync();
        row.HaltedReason.Should().Be("r2 failed at 2.0.0");
        row.HaltedReplicaId.Should().Be("r2");
        row.HaltedFaults.Should().ContainKey("k1");
        row.HaltId.Should().Be(turnHalt).And.NotBe(written!.Value, "the turn's failure is a halt the operator has not been shown");
        row.OutcomeReason.Should().Be("instance x did not start");
    }

    [Fact]
    public async Task A_succeeded_release_beside_a_written_halt_keeps_its_halt_id()
    {
        var turn = await ClaimAsync(_a, "r1");
        var written = await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(3))), Guid.NewGuid(), "r2 failed", "r2", _ct);

        await Turns.ReleaseAsync(Type, _a, turn, "r1", TurnOutcome.Succeeded, "ok", Guid.NewGuid(), _ct);

        var row = await RowAsync();
        row.Released.Should().BeTrue();
        row.Halted.Should().BeTrue();
        row.HaltId.Should().Be(written!.Value);
        row.HaltedReason.Should().Be("r2 failed");
    }

    [Fact]
    public async Task A_did_not_run_release_records_no_halt_and_leaves_the_interrupted_count()
    {
        var first = await ClaimAsync(_a, "r1");
        await Turns.ReleaseAsync(Type, _a, first, "r1", TurnOutcome.DidNotRun, "not ready", Guid.NewGuid(), _ct);

        var row = await RowAsync();
        row.Halted.Should().BeFalse();
        row.Outcome.Should().Be(TurnOutcomeFunction.Wire(TurnOutcome.DidNotRun));
        row.OutcomeReason.Should().Be("not ready");

        var second = await ClaimAsync(_a, "r1");
        await Turns.ReleaseAsync(Type, _a, second, "r1", TurnOutcome.Interrupted, "stopping", Guid.NewGuid(), _ct);
        (await RowAsync()).Halted.Should().BeFalse("a turn that did not run is not an interrupted one");
    }

    [Fact]
    public async Task A_did_not_run_release_does_not_reset_an_earlier_interruption()
    {
        var first = await ClaimAsync(_a, "r1");
        await Turns.ReleaseAsync(Type, _a, first, "r1", TurnOutcome.Interrupted, "stopping", Guid.NewGuid(), _ct);
        var second = await ClaimAsync(_a, "r1");
        await Turns.ReleaseAsync(Type, _a, second, "r1", TurnOutcome.DidNotRun, "not ready", Guid.NewGuid(), _ct);
        var third = await ClaimAsync(_a, "r1");

        await Turns.ReleaseAsync(Type, _a, third, "r1", TurnOutcome.Interrupted, "stopping", Guid.NewGuid(), _ct);

        (await RowAsync()).Halted.Should().BeTrue("the second interrupted turn of the intent halts");
    }

    [Fact]
    public async Task Record_faults_sets_a_halt_on_a_row_with_none_naming_the_faults_replica_and_reason()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        var halt = Guid.NewGuid();

        var written = await Turns.RecordFaultsAsync(
            Type, _a, null, Faults(("k1", Fault(3, 2, "restore threw", "r2"))), halt, "r2 failed at 2.0.0: restore threw", "r2", _ct);

        written.Should().Be(halt);
        var row = await RowAsync();
        row.Halted.Should().BeTrue();
        row.HaltId.Should().Be(halt);
        row.ShownHaltId.Should().Be(halt);
        row.HaltedReplicaId.Should().Be("r2");
        row.HaltedReason.Should().Be("r2 failed at 2.0.0: restore threw");
        row.HaltedFaults.Should().Equal(new Dictionary<string, RollFaultEntry> { ["k1"] = Fault(3, 2, "restore threw", "r2") });
        row.Released.Should().BeTrue();
    }

    [Fact]
    public async Task Record_faults_adds_a_key_to_an_existing_halt_with_a_new_halt_id()
    {
        var turnHalt = await FailedTurnAsync(_a, "turn failed");
        var second = Guid.NewGuid();

        (await Turns.RecordFaultsAsync(Type, _a, turnHalt, Faults(("k1", Fault(3))), second, "r2 failed", "r2", _ct)).Should().Be(second);

        var row = await RowAsync();
        row.HaltId.Should().Be(second);
        row.HaltedReason.Should().Be("turn failed", "the halt keeps the reason it was first written with");
        row.HaltedReplicaId.Should().Be("r1");
        row.HaltedFaults.Keys.Should().BeEquivalentTo("k1");

        var third = Guid.NewGuid();
        (await Turns.RecordFaultsAsync(Type, _a, second, Faults(("k1", Fault(3)), ("k2", Fault(1))), third, "r3 failed", "r3", _ct))
            .Should().Be(third);
        (await RowAsync()).HaltedFaults.Keys.Should().BeEquivalentTo("k1", "k2");
    }

    [Fact]
    public async Task Record_faults_refreshes_a_listed_keys_sequence_and_count_and_keeps_the_halt_id()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        var halt = (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(3, 1, "first"))), Guid.NewGuid(), "r2 failed", "r2", _ct))!.Value;

        (await Turns.RecordFaultsAsync(Type, _a, halt, Faults(("k1", Fault(5, 2, "again"))), halt, "ignored", "r9", _ct)).Should().Be(halt);

        var row = await RowAsync();
        row.HaltId.Should().Be(halt);
        row.HaltedFaults["k1"].Should().Be(Fault(5, 2, "again"));
        row.HaltedReason.Should().Be("r2 failed");
    }

    [Fact]
    public async Task Of_two_overlapping_refreshes_the_higher_sequence_survives()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        var halt = (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(3))), Guid.NewGuid(), "r2 failed", "r2", _ct))!.Value;
        await Turns.RecordFaultsAsync(Type, _a, halt, Faults(("k1", Fault(9, 3))), halt, "r2 failed", "r2", _ct);

        (await Turns.RecordFaultsAsync(Type, _a, halt, Faults(("k1", Fault(7, 2))), halt, "r2 failed", "r2", _ct)).Should().Be(halt);

        (await RowAsync()).HaltedFaults["k1"].Should().Be(Fault(9, 3));
    }

    [Fact]
    public async Task Record_faults_writes_nothing_when_the_halt_id_differs_from_the_one_read()
    {
        var halt = await FailedTurnAsync(_a, "turn failed");

        (await Turns.RecordFaultsAsync(Type, _a, Guid.NewGuid(), Faults(("k1", Fault(1))), Guid.NewGuid(), "r2 failed", "r2", _ct))
            .Should().BeNull();
        (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(1))), Guid.NewGuid(), "r2 failed", "r2", _ct))
            .Should().BeNull("a halt was written since this caller read none");

        var row = await RowAsync();
        row.HaltId.Should().Be(halt);
        row.HaltedFaults.Should().BeEmpty();
    }

    [Fact]
    public async Task Record_faults_writes_nothing_on_a_given_up_row_or_another_intents_row()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);

        (await Turns.RecordFaultsAsync(Type, _b, null, Faults(("k1", Fault(1))), Guid.NewGuid(), "r2 failed", "r2", _ct)).Should().BeNull();
        (await RowAsync()).Halted.Should().BeFalse();

        await Turns.GiveUpAsync(Type, _a, "bob", _ct);
        (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(1))), Guid.NewGuid(), "r2 failed", "r2", _ct)).Should().BeNull();

        var row = await RowAsync();
        row.Halted.Should().BeFalse();
        row.HaltedFaults.Should().BeEmpty();
    }

    [Fact]
    public async Task Record_faults_on_an_expired_unreleased_row_writes_did_not_finish_and_leaves_it_unreleased()
    {
        var turn = await ClaimAsync(_a, "r1");
        await AgeAsync(Type, Lease + Past);
        (await RowAsync()).ShownHaltId.Should().Be(turn);
        var halt = Guid.NewGuid();

        (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(1))), halt, "r2 failed", "r2", _ct)).Should().Be(halt);

        var row = await RowAsync();
        row.Released.Should().BeFalse();
        row.HaltId.Should().Be(halt);
        row.ShownHaltId.Should().Be(halt);
        row.HaltedReplicaId.Should().Be("r1", "the halt is the turn that did not finish");
        row.HaltedReason.Should().Contain("did not finish");
        row.HaltedFaults.Keys.Should().BeEquivalentTo("k1");
    }

    [Fact]
    public async Task Retry_matches_by_halt_id()
    {
        var halt = await FailedTurnAsync(_a);

        (await Turns.RetryAsync(Type, _a, Guid.NewGuid(), "alice", _ct)).Should().BeFalse();
        (await Turns.RetryAsync(Type, _b, halt, "alice", _ct)).Should().BeFalse("the row is A's");
        (await RowAsync()).HaltId.Should().Be(halt);

        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeTrue();
        (await RowAsync()).Halted.Should().BeFalse();
    }

    [Fact]
    public async Task Retry_matches_by_turn_id_only_when_no_halt_is_written_and_the_row_is_expired_unreleased_and_past_the_fence_bound()
    {
        var turn = await ClaimAsync(_a, "r1");
        (await Turns.RetryAsync(Type, _a, turn, "alice", _ct)).Should().BeFalse("the turn is live");
        await AgeAsync(Type, Lease + Past);
        (await Turns.RetryAsync(Type, _a, turn, "alice", _ct)).Should().BeFalse("its fence may still stand");
        await AgeAsync(Type, MaxHold);

        (await Turns.RetryAsync(Type, _a, turn, "alice", _ct)).Should().BeTrue();

        var row = await RowAsync();
        row.Released.Should().BeTrue();
        row.Halted.Should().BeFalse();
        row.Outcome.Should().Be("retried");
    }

    [Fact]
    public async Task Retry_by_turn_id_is_refused_once_a_halt_is_written_on_the_row()
    {
        var turn = await ClaimAsync(_a, "r1");
        await AgeAsync(Type, Lease + MaxHold + Past);
        var halt = (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(1))), Guid.NewGuid(), "r2 failed", "r2", _ct))!.Value;

        (await Turns.RetryAsync(Type, _a, turn, "alice", _ct)).Should().BeFalse("the operator must name the halt that gained a fault");
        (await RowAsync()).HaltId.Should().Be(halt);

        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeTrue();
    }

    [Fact]
    public async Task Retry_never_acts_on_an_unreleased_row_inside_the_fence_bound_halted_or_not()
    {
        var turn = await ClaimAsync(_a, "r1");
        var halt = (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(1))), Guid.NewGuid(), "r2 failed", "r2", _ct))!.Value;

        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeFalse("the turn is live");
        await AgeAsync(Type, Lease + Past);
        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeFalse("its fence may still stand");
        (await Turns.RetryAsync(Type, _a, turn, "alice", _ct)).Should().BeFalse();

        var row = await RowAsync();
        row.HaltId.Should().Be(halt);
        row.Released.Should().BeFalse();

        await AgeAsync(Type, MaxHold);
        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeTrue();
    }

    [Fact]
    public async Task Retry_merges_the_faults_into_the_acknowledgements_at_the_higher_sequence_per_key()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        var first = (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(5)), ("k2", Fault(3))), Guid.NewGuid(), "r2 failed", "r2", _ct))!.Value;
        await Turns.RetryAsync(Type, _a, first, "alice", _ct);
        var second = (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(2)), ("k3", Fault(1))), Guid.NewGuid(), "r2 failed", "r2", _ct))!.Value;

        (await Turns.RetryAsync(Type, _a, second, "alice", _ct)).Should().BeTrue();

        (await RowAsync()).Acknowledged.Should().Equal(new Dictionary<string, long> { ["k1"] = 5, ["k2"] = 3, ["k3"] = 1 });
    }

    [Fact]
    public async Task Retry_clears_the_halt_its_id_and_its_list_records_retried_and_resets_the_interrupted_count()
    {
        var first = await ClaimAsync(_a, "r1");
        await Turns.ReleaseAsync(Type, _a, first, "r1", TurnOutcome.Interrupted, "stopping", Guid.NewGuid(), _ct);
        var second = await ClaimAsync(_a, "r1");
        var halt = Guid.NewGuid();
        await Turns.ReleaseAsync(Type, _a, second, "r1", TurnOutcome.Interrupted, "stopping", halt, _ct);
        await Turns.RecordFaultsAsync(Type, _a, halt, Faults(("k1", Fault(1))), halt, "ignored", "r2", _ct);

        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeTrue();

        var row = await RowAsync();
        row.Halted.Should().BeFalse();
        row.HaltId.Should().BeNull();
        row.ShownHaltId.Should().BeNull();
        row.HaltedReason.Should().BeNull();
        row.HaltedFaults.Should().BeEmpty();
        row.Outcome.Should().Be("retried");
        row.RetriedAtUtc.Should().NotBeNull();
        row.Released.Should().BeTrue();

        var third = await ClaimAsync(_a, "r1");
        await Turns.ReleaseAsync(Type, _a, third, "r1", TurnOutcome.Interrupted, "stopping", Guid.NewGuid(), _ct);
        (await RowAsync()).Halted.Should().BeFalse("the retry reset the interrupted count");
    }

    [Fact]
    public async Task An_entry_without_a_latest_sequence_never_writes_a_json_null()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        var halt = (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(4))), Guid.NewGuid(), "r2 failed", "r2", _ct))!.Value;
        await PlantFaultWithoutSequenceAsync(Type, "k-broken");

        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeTrue();

        (await RowAsync()).Acknowledged.Should().Equal(new Dictionary<string, long> { ["k1"] = 4 });
    }

    [Fact]
    public async Task A_second_retry_matches_nothing()
    {
        var halt = await FailedTurnAsync(_a);
        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeTrue();
        var after = await RowAsync();

        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeFalse();

        (await RowAsync()).RetriedAtUtc.Should().Be(after.RetriedAtUtc);
    }

    [Fact]
    public async Task Retry_after_a_refresh_acknowledges_the_refreshed_sequence()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        var halt = (await Turns.RecordFaultsAsync(Type, _a, null, Faults(("k1", Fault(3))), Guid.NewGuid(), "r2 failed", "r2", _ct))!.Value;
        await Turns.RecordFaultsAsync(Type, _a, halt, Faults(("k1", Fault(8))), halt, "r2 failed", "r2", _ct);

        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeTrue("a refresh keeps the halt the operator was shown");

        (await RowAsync()).Acknowledged.Should().Equal(new Dictionary<string, long> { ["k1"] = 8 });
    }

    [Fact]
    public async Task Retry_is_refused_on_a_given_up_row()
    {
        var halt = await FailedTurnAsync(_a);
        await Turns.GiveUpAsync(Type, _a, "bob", _ct);

        (await Turns.RetryAsync(Type, _a, halt, "alice", _ct)).Should().BeFalse();

        (await RowAsync()).HaltId.Should().Be(halt);
    }

    [Fact]
    public async Task Give_up_matches_only_this_intents_row()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);

        (await Turns.GiveUpAsync(Type, _b, "bob", _ct)).Should().BeFalse();
        (await RowAsync()).GivenUp.Should().BeFalse();

        (await Turns.GiveUpAsync(Type, _a, "bob", _ct)).Should().BeTrue();

        var row = await RowAsync();
        row.GivenUp.Should().BeTrue();
        row.GivenUpBy.Should().Be("bob");
        row.GivenUpAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Give_up_is_refused_while_a_turn_is_live_and_before_an_unreleased_rows_fence_bound()
    {
        await ClaimAsync(_a, "r1");
        (await Turns.GiveUpAsync(Type, _a, "bob", _ct)).Should().BeFalse("the turn is live");
        await AgeAsync(Type, Lease + Past);
        (await Turns.GiveUpAsync(Type, _a, "bob", _ct)).Should().BeFalse("its fence may still stand");
        (await RowAsync()).GivenUp.Should().BeFalse();

        await AgeAsync(Type, MaxHold);

        (await Turns.GiveUpAsync(Type, _a, "bob", _ct)).Should().BeTrue();
    }

    [Fact]
    public async Task Give_up_records_an_unreleased_row_as_did_not_finish()
    {
        var turn = await ClaimAsync(_a, "r1");
        await AgeAsync(Type, Lease + MaxHold + Past);

        await Turns.GiveUpAsync(Type, _a, "bob", _ct);

        var row = await RowAsync();
        row.Released.Should().BeTrue();
        row.Halted.Should().BeTrue();
        row.HaltedReplicaId.Should().Be("r1");
        row.HaltedReason.Should().Contain("did not finish");
        row.Outcome.Should().Be("unfinished");
        row.TurnId.Should().Be(turn);
    }

    [Fact]
    public async Task Give_up_of_a_released_unhalted_row_records_no_halt()
    {
        var turn = await ClaimAsync(_a, "r1");
        await Turns.ReleaseAsync(Type, _a, turn, "r1", TurnOutcome.Succeeded, "ok", Guid.NewGuid(), _ct);

        await Turns.GiveUpAsync(Type, _a, "bob", _ct);

        var row = await RowAsync();
        row.Halted.Should().BeFalse();
        row.HaltedReason.Should().BeNull();
        row.Outcome.Should().Be("succeeded");
    }

    [Fact]
    public async Task Give_up_keeps_a_written_halt()
    {
        var halt = await FailedTurnAsync(_a, "instance x did not start");

        await Turns.GiveUpAsync(Type, _a, "bob", _ct);

        var row = await RowAsync();
        row.HaltId.Should().Be(halt);
        row.HaltedReason.Should().Be("instance x did not start");
        row.HaltedReplicaId.Should().Be("r1");
        row.Outcome.Should().Be("failed");
    }

    [Fact]
    public async Task Give_up_leaves_the_acknowledgements()
    {
        var halt = await FailedTurnAsync(_a);
        await Turns.RecordFaultsAsync(Type, _a, halt, Faults(("k1", Fault(6))), halt, "r2 failed", "r2", _ct);
        await Turns.RetryAsync(Type, _a, halt, "alice", _ct);

        await Turns.GiveUpAsync(Type, _a, "bob", _ct);

        (await RowAsync()).Acknowledged.Should().Equal(new Dictionary<string, long> { ["k1"] = 6 });
    }

    [Fact]
    public async Task Give_up_cannot_be_applied_twice()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        await Turns.GiveUpAsync(Type, _a, "bob", _ct);
        var first = await RowAsync();

        (await Turns.GiveUpAsync(Type, _a, "carol", _ct)).Should().BeFalse();

        var row = await RowAsync();
        row.GivenUpBy.Should().Be("bob");
        row.GivenUpAtUtc.Should().Be(first.GivenUpAtUtc);
    }

    [Fact]
    public async Task The_read_reports_live_fence_may_stand_halted_given_up_and_the_shown_halt_id()
    {
        await Turns.AdoptAsync(Type, _a, V, null, _ct);
        var adopted = await RowAsync();
        (adopted.Live, adopted.FenceMayStand, adopted.Halted, adopted.GivenUp, adopted.ShownHaltId)
            .Should().Be((false, false, false, false, (Guid?)null));

        var turn = Guid.NewGuid();
        await Turns.ClaimAsync(Type, _a, V, "r1", turn, _ct);
        var live = await RowAsync();
        (live.Live, live.FenceMayStand, live.Halted, live.ShownHaltId).Should().Be((true, false, false, (Guid?)null));
        live.FenceBoundUtc.Should().Be(live.ExpiresAtUtc + MaxHold);

        await AgeAsync(Type, Lease + Past);
        var expired = await RowAsync();
        (expired.Live, expired.FenceMayStand, expired.Halted, expired.ShownHaltId).Should().Be((false, true, true, (Guid?)turn));
        expired.HaltedReplicaId.Should().Be("r1");
        expired.Age.Should().BeGreaterThanOrEqualTo(Lease + Past);

        await AgeAsync(Type, MaxHold);
        var bound = await RowAsync();
        (bound.Live, bound.FenceMayStand, bound.Halted, bound.ShownHaltId).Should().Be((false, false, true, (Guid?)turn));

        await Turns.GiveUpAsync(Type, _a, "bob", _ct);
        (await RowAsync()).GivenUp.Should().BeTrue();
    }

    protected static RollFaultEntry Fault(long sequence, int count = 1, string reason = "boom", string replica = "r2") =>
        new(sequence, count, reason, replica);

    protected static IReadOnlyDictionary<string, RollFaultEntry> Faults(params (string Key, RollFaultEntry Entry)[] faults) =>
        faults.ToDictionary(f => f.Key, f => f.Entry, StringComparer.Ordinal);

    protected async Task<PluginRollRow> RowAsync(string type = Type) =>
        await Turns.ReadAsync(type, _ct) ?? throw new InvalidOperationException("no row");

    private async Task<Guid> ClaimAsync(Guid intent, string replica, string target = V)
    {
        if (await Turns.ReadAsync(Type, _ct) is null)
        {
            await Turns.AdoptAsync(Type, intent, target, null, _ct);
        }

        var turn = Guid.NewGuid();
        (await Turns.ClaimAsync(Type, intent, target, replica, turn, _ct)).Should().BeTrue("the scenario needs the claim");
        return turn;
    }

    private async Task<Guid> FailedTurnAsync(Guid intent, string reason = "boom")
    {
        var turn = await ClaimAsync(intent, "r1");
        var halt = Guid.NewGuid();
        (await Turns.ReleaseAsync(Type, intent, turn, "r1", TurnOutcome.Failed, reason, halt, _ct)).Should().BeTrue();
        return halt;
    }
}
