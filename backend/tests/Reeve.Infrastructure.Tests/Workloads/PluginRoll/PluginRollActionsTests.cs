using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class PluginRollActionsTests
{
    private const string Type = "com.example.sink";
    private const string Target = "2.0.0";
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(120);

    private readonly Guid _intent = Guid.NewGuid();
    private readonly Guid _instance = Guid.NewGuid();
    private readonly Guid _actor = Guid.NewGuid();
    private readonly InMemoryPluginRollTurns _db = new(Lease, TimeSpan.FromSeconds(300), MaxHold);
    private readonly IWorkloadUpdateReadService _updates = Substitute.For<IWorkloadUpdateReadService>();
    private readonly IWorkloadInstanceRepository _workloads = Substitute.For<IWorkloadInstanceRepository>();
    private readonly RecordingAudit _audit = new();
    private IPluginRollTurns _port;

    public PluginRollActionsTests()
    {
        _port = _db;
        IntentIs(PluginRollStage.StageId);
        _workloads.ListByPluginInstanceAsync(_instance, Arg.Any<CancellationToken>())
            .Returns([WorkloadInstance.Create(Guid.NewGuid(), _instance, Type, "adapter", DateTimeOffset.UtcNow)]);
        _db.AdoptAsync(Type, _intent, Target, null, default).GetAwaiter().GetResult();
    }

    public enum RollAction
    {
        Retry,
        GiveUp,
    }

    public enum NotOpen
    {
        Ended,
        AtAnotherStage,
        BeforeAnyStage,
    }

    [Fact]
    public async Task Get_roll_returns_the_row_with_its_halt_id()
    {
        await FailedTurnAsync("replica-a", "the adapter did not start");
        var key = await AddFaultAsync("replica-a", sequence: 4);
        var row = await RowAsync();

        var result = await Actions().ReadAsync(_intent, default);

        result.Status.Should().Be(PluginRollActionStatus.Ok);
        var roll = result.Roll!;
        roll.IntentId.Should().Be(_intent);
        roll.PluginTypeId.Should().Be(Type);
        roll.TargetVersion.Should().Be(Target);
        roll.Halted.Should().BeTrue();
        roll.HaltId.Should().Be(row.ShownHaltId!.Value);
        roll.HaltedReplicaId.Should().Be("replica-a");
        roll.HaltedReason.Should().Contain("the adapter did not start");
        roll.Faults.Should().ContainSingle().Which.Should().Match<Reeve.Contracts.Workloads.PluginRollFault>(f =>
            f.Key == key && f.LatestSequence == 4 && f.ReplicaId == "replica-a");
    }

    [Fact]
    public async Task Get_roll_of_a_turn_that_did_not_finish_shows_its_turn_id_as_the_halt_id()
    {
        var turn = await ClaimAsync("replica-a");
        _db.Advance(Lease + TimeSpan.FromSeconds(1));

        var roll = (await Actions().ReadAsync(_intent, default)).Roll!;

        roll.Halted.Should().BeTrue();
        roll.HaltId.Should().Be(turn);
        roll.Released.Should().BeFalse();
        roll.FenceBoundUtc.Should().Be((await RowAsync()).FenceBoundUtc);
    }

    [Fact]
    public async Task Get_roll_for_an_intent_whose_row_is_another_intents_is_404()
    {
        var other = Guid.NewGuid();
        await TakenByAsync(other);

        var result = await Actions().ReadAsync(_intent, default);

        result.Status.Should().Be(PluginRollActionStatus.NotFound);
        result.Message.Should().Contain(other.ToString()).And.Contain(_intent.ToString());
        result.Roll.Should().BeNull("another update's row is not this update's to show");
    }

    [Fact]
    public async Task Get_roll_for_an_unknown_intent_or_one_with_no_row_is_404()
    {
        var unknown = Guid.NewGuid();
        (await Actions().ReadAsync(unknown, default)).Status.Should().Be(PluginRollActionStatus.NotFound);

        var fresh = new InMemoryPluginRollTurns(Lease, TimeSpan.FromSeconds(300), MaxHold);
        _port = fresh;
        var result = await Actions().ReadAsync(_intent, default);
        result.Status.Should().Be(PluginRollActionStatus.NotFound);
        result.Message.Should().Contain(Type);
    }

    [Fact]
    public async Task Retry_with_the_shown_halt_id_clears_the_halt_acknowledges_exactly_its_faults_and_is_audited_with_the_actor()
    {
        await FailedTurnAsync("replica-a", "boom");
        var first = await AddFaultAsync("replica-a", sequence: 3);
        var second = await AddFaultAsync("replica-b", sequence: 7);
        var shown = (await RowAsync()).ShownHaltId!.Value;

        var result = await Actions().RetryAsync(_intent, shown, _actor, default);

        result.Status.Should().Be(PluginRollActionStatus.Ok, result.Message);
        result.Message.Should().Contain(shown.ToString());
        var row = await RowAsync();
        row.Halted.Should().BeFalse();
        row.HaltId.Should().BeNull();
        row.Outcome.Should().Be("retried");
        row.Acknowledged.Should().BeEquivalentTo(new Dictionary<string, long> { [first] = 3, [second] = 7 });
        result.Roll!.Halted.Should().BeFalse("the answer carries the row after the write");

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.ActorUserId.Should().Be(_actor);
        entry.Action.Should().Be(PluginRollActions.RetriedAction);
        entry.EntityId.Should().Be(_intent);
        Metadata(entry).GetProperty("HaltId").GetGuid().Should().Be(shown);
        Metadata(entry).GetProperty("PluginTypeId").GetString().Should().Be(Type);
    }

    [Fact]
    public async Task Retry_with_a_stale_halt_id_is_409_with_the_current_one_and_writes_nothing()
    {
        await FailedTurnAsync("replica-a", "boom");
        var before = await RowAsync();
        var stale = Guid.NewGuid();

        var result = await Actions().RetryAsync(_intent, stale, _actor, default);

        result.Status.Should().Be(PluginRollActionStatus.Conflict);
        result.CurrentHaltId.Should().Be(before.ShownHaltId);
        result.Message.Should().Contain(stale.ToString()).And.Contain(before.ShownHaltId!.Value.ToString());
        (await RowAsync()).Should().BeEquivalentTo(before);
        _audit.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Retry_after_the_halt_gained_a_key_is_409_with_the_new_halt_id_and_acknowledges_nothing()
    {
        await FailedTurnAsync("replica-a", "boom");
        var first = await AddFaultAsync("replica-a", sequence: 1);
        var shown = (await RowAsync()).ShownHaltId!.Value;
        var added = await AddFaultAsync("replica-b", sequence: 2);
        var current = (await RowAsync()).ShownHaltId!.Value;
        current.Should().NotBe(shown, "a halt that gained a key is a different halt");

        var refused = await Actions().RetryAsync(_intent, shown, _actor, default);

        refused.Status.Should().Be(PluginRollActionStatus.Conflict);
        refused.CurrentHaltId.Should().Be(current);
        (await RowAsync()).Acknowledged.Should().BeEmpty("the operator was not shown the fault added since");

        var accepted = await Actions().RetryAsync(_intent, current, _actor, default);
        accepted.Status.Should().Be(PluginRollActionStatus.Ok);
        (await RowAsync()).Acknowledged.Keys.Should().BeEquivalentTo([first, added]);
    }

    [Fact]
    public async Task A_retry_that_loses_its_race_to_a_fault_write_is_409_with_the_new_halt_id()
    {
        await FailedTurnAsync("replica-a", "boom");
        var shown = (await RowAsync()).ShownHaltId!.Value;
        var racing = new FaultWriteBeforeRetry(_db, _intent);
        _port = racing;

        var result = await Actions().RetryAsync(_intent, shown, _actor, default);

        result.Status.Should().Be(PluginRollActionStatus.Conflict);
        result.CurrentHaltId.Should().Be(racing.WrittenHaltId).And.NotBe(shown);
        (await RowAsync()).Halted.Should().BeTrue();
        _audit.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_retry_is_409()
    {
        await FailedTurnAsync("replica-a", "boom");
        var shown = (await RowAsync()).ShownHaltId!.Value;

        (await Actions().RetryAsync(_intent, shown, _actor, default)).Status.Should().Be(PluginRollActionStatus.Ok);
        var again = await Actions().RetryAsync(_intent, shown, _actor, default);

        again.Status.Should().Be(PluginRollActionStatus.Conflict);
        again.CurrentHaltId.Should().BeNull("the walk is no longer halted");
        _audit.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task Give_up_during_a_live_turn_is_409_with_the_time()
    {
        await ClaimAsync("replica-a");
        var row = await RowAsync();
        row.Live.Should().BeTrue();

        var result = await Actions().GiveUpAsync(_intent, _actor, default);

        result.Status.Should().Be(PluginRollActionStatus.Conflict);
        result.NotBeforeUtc.Should().Be(row.FenceBoundUtc);
        result.Message.Should().Contain("replica-a").And.Contain("running");
        (await RowAsync()).GivenUp.Should().BeFalse();
        _audit.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(RollAction.Retry)]
    [InlineData(RollAction.GiveUp)]
    public async Task Either_over_an_unreleased_row_inside_the_fence_bound_is_409_with_the_time(RollAction action)
    {
        var turn = await ClaimAsync("replica-a");
        _db.Advance(Lease + TimeSpan.FromSeconds(1));
        var row = await RowAsync();
        row.FenceMayStand.Should().BeTrue();

        var refused = await ActAsync(action, turn);

        refused.Status.Should().Be(PluginRollActionStatus.Conflict);
        refused.NotBeforeUtc.Should().Be(row.ExpiresAtUtc!.Value + MaxHold);
        refused.Message.Should().Contain("replica-a");
        _audit.Entries.Should().BeEmpty();

        _db.Advance(MaxHold);
        var accepted = await ActAsync(action, turn);
        accepted.Status.Should().Be(PluginRollActionStatus.Ok, accepted.Message);
        _audit.Entries.Should().ContainSingle();
    }

    [Theory]
    [InlineData(RollAction.Retry, NotOpen.Ended)]
    [InlineData(RollAction.Retry, NotOpen.AtAnotherStage)]
    [InlineData(RollAction.Retry, NotOpen.BeforeAnyStage)]
    [InlineData(RollAction.GiveUp, NotOpen.Ended)]
    [InlineData(RollAction.GiveUp, NotOpen.AtAnotherStage)]
    [InlineData(RollAction.GiveUp, NotOpen.BeforeAnyStage)]
    public async Task Either_for_an_ended_intent_or_one_not_at_this_stage_is_409_and_writes_nothing(RollAction action, NotOpen state)
    {
        await FailedTurnAsync("replica-a", "boom");
        var before = await RowAsync();
        switch (state)
        {
            case NotOpen.Ended:
                IntentIs(PluginRollStage.StageId, terminal: true);
                break;
            case NotOpen.AtAnotherStage:
                IntentIs(WorkloadUpdateStages.CommitVersion);
                break;
            default:
                IntentIs(null);
                break;
        }

        var result = await ActAsync(action, before.ShownHaltId!.Value);

        result.Status.Should().Be(PluginRollActionStatus.Conflict);
        result.Message.Should().Contain(_intent.ToString());
        (await RowAsync()).Should().BeEquivalentTo(before);
        _audit.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(RollAction.Retry)]
    [InlineData(RollAction.GiveUp)]
    public async Task Either_over_another_intents_row_is_409_and_writes_nothing(RollAction action)
    {
        var other = Guid.NewGuid();
        await TakenByAsync(other);
        var before = await RowAsync();

        var result = await ActAsync(action, before.TurnId);

        result.Status.Should().Be(PluginRollActionStatus.Conflict);
        result.Message.Should().Contain(other.ToString());
        result.CurrentHaltId.Should().BeNull("another update's halt is not this update's to retry");
        (await RowAsync()).Should().BeEquivalentTo(before);
        _audit.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(RollAction.Retry)]
    [InlineData(RollAction.GiveUp)]
    public async Task Either_for_an_unknown_intent_is_404(RollAction action)
    {
        _updates.GetIntentAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((WorkloadUpdateIntentResponse?)null);

        var result = await ActAsync(action, Guid.NewGuid());

        result.Status.Should().Be(PluginRollActionStatus.NotFound);
        _audit.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Give_up_is_audited_with_the_actor_and_answers_unless_the_update_completes_first()
    {
        await FailedTurnAsync("replica-a", "boom");
        var shown = (await RowAsync()).ShownHaltId!.Value;

        var result = await Actions().GiveUpAsync(_intent, _actor, default);

        result.Status.Should().Be(PluginRollActionStatus.Ok, result.Message);
        result.Message.Should().Be(PluginRollActions.GiveUpAccepted);
        var row = await RowAsync();
        row.GivenUp.Should().BeTrue();
        row.GivenUpBy.Should().Be(_actor.ToString());
        row.HaltedReason.Should().Contain("boom", "the stage's message quotes the halt that was given up");
        result.Roll!.GivenUp.Should().BeTrue();

        var entry = _audit.Entries.Should().ContainSingle().Subject;
        entry.ActorUserId.Should().Be(_actor);
        entry.Action.Should().Be(PluginRollActions.GivenUpAction);
        entry.EntityId.Should().Be(_intent);
        Metadata(entry).GetProperty("HaltId").GetGuid().Should().Be(shown);
    }

    [Fact]
    public async Task Give_up_before_the_first_turn_is_accepted()
    {
        var result = await Actions().GiveUpAsync(_intent, _actor, default);

        result.Status.Should().Be(PluginRollActionStatus.Ok, result.Message);
        (await RowAsync()).GivenUp.Should().BeTrue();
    }

    [Fact]
    public async Task After_give_up_a_second_give_up_and_a_retry_are_409()
    {
        await FailedTurnAsync("replica-a", "boom");
        var shown = (await RowAsync()).ShownHaltId!.Value;
        (await Actions().GiveUpAsync(_intent, _actor, default)).Status.Should().Be(PluginRollActionStatus.Ok);

        var again = await Actions().GiveUpAsync(_intent, _actor, default);
        var retry = await Actions().RetryAsync(_intent, shown, _actor, default);

        again.Status.Should().Be(PluginRollActionStatus.Conflict);
        again.Message.Should().Contain(_actor.ToString());
        retry.Status.Should().Be(PluginRollActionStatus.Conflict);
        _audit.Entries.Should().ContainSingle();
    }

    private PluginRollActions Actions() => new(_updates, _workloads, _port, _audit);

    private Task<PluginRollActionResult> ActAsync(RollAction action, Guid haltId) => action == RollAction.Retry
        ? Actions().RetryAsync(_intent, haltId, _actor, default)
        : Actions().GiveUpAsync(_intent, _actor, default);

    private void IntentIs(string? stage, bool terminal = false) =>
        _updates.GetIntentAsync(_intent, Arg.Any<CancellationToken>()).Returns(new WorkloadUpdateIntentResponse
        {
            Id = _intent,
            GroupInstanceId = _instance,
            ToVersion = Target,
            Phase = terminal ? "Completed" : "InProgress",
            CurrentStage = stage,
            Direction = "Forward",
            Outcome = terminal ? "Completed" : "InProgress",
            IsTerminal = terminal,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            PhaseEnteredAtUtc = DateTimeOffset.UtcNow,
        });

    private async Task<PluginRollRow> RowAsync() => (await _db.ReadAsync(Type, default))!;

    private async Task<Guid> ClaimAsync(string replica)
    {
        var turn = Guid.NewGuid();
        (await _db.ClaimAsync(Type, _intent, Target, replica, turn, default)).Should().BeTrue();
        return turn;
    }

    private async Task FailedTurnAsync(string replica, string reason)
    {
        var turn = await ClaimAsync(replica);
        (await _db.ReleaseAsync(Type, _intent, turn, replica, TurnOutcome.Failed, reason, Guid.NewGuid(), default))
            .Should().BeTrue();
    }

    private static string FaultKeyOf(string replica) =>
        RollFaultKey.Of(new OccurrenceKey(replica, Guid.NewGuid(), new FaultSubject.Registration(Type), Target));

    private async Task<string> AddFaultAsync(string replica, long sequence)
    {
        var key = FaultKeyOf(replica);
        var read = (await RowAsync()).HaltId;
        var written = await _db.RecordFaultsAsync(
            Type, _intent, read, new Dictionary<string, RollFaultEntry> { [key] = new(sequence, 1, "boom", replica) },
            Guid.NewGuid(), $"{replica} failed at {Target}", replica, default);
        written.Should().NotBeNull();
        return key;
    }

    private async Task TakenByAsync(Guid other)
    {
        (await _db.AdoptAsync(Type, other, Target, _intent, default)).Should().BeTrue();
    }

    private static JsonElement Metadata(AuditEntry entry) =>
        JsonSerializer.SerializeToElement(entry.Metadata, entry.Metadata!.GetType());

    private sealed class RecordingAudit : IAuditWriter
    {
        public List<AuditEntry> Entries { get; } = [];

        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class FaultWriteBeforeRetry(InMemoryPluginRollTurns db, Guid intent) : IPluginRollTurns
    {
        public Guid? WrittenHaltId { get; private set; }

        public Task<PluginRollRow?> ReadAsync(string pluginTypeId, CancellationToken ct) => db.ReadAsync(pluginTypeId, ct);

        public Task<bool> AdoptAsync(string pluginTypeId, Guid intentId, string targetVersion, Guid? checkedOwner, CancellationToken ct)
            => db.AdoptAsync(pluginTypeId, intentId, targetVersion, checkedOwner, ct);

        public Task<bool> ClaimAsync(
            string pluginTypeId, Guid intentId, string targetVersion, string replicaId, Guid turnId, CancellationToken ct)
            => db.ClaimAsync(pluginTypeId, intentId, targetVersion, replicaId, turnId, ct);

        public Task<RenewResult> RenewAsync(string pluginTypeId, Guid intentId, Guid turnId, CancellationToken ct)
            => db.RenewAsync(pluginTypeId, intentId, turnId, ct);

        public Task<bool> ReleaseAsync(
            string pluginTypeId, Guid intentId, Guid turnId, string replicaId,
            TurnOutcome outcome, string reason, Guid newHaltId, CancellationToken ct)
            => db.ReleaseAsync(pluginTypeId, intentId, turnId, replicaId, outcome, reason, newHaltId, ct);

        public Task<Guid?> RecordFaultsAsync(
            string pluginTypeId, Guid intentId, Guid? readHaltId, IReadOnlyDictionary<string, RollFaultEntry> faults,
            Guid haltId, string reason, string replicaId, CancellationToken ct)
            => db.RecordFaultsAsync(pluginTypeId, intentId, readHaltId, faults, haltId, reason, replicaId, ct);

        public async Task<bool> RetryAsync(string pluginTypeId, Guid intentId, Guid shownHaltId, string actor, CancellationToken ct)
        {
            var read = (await db.ReadAsync(pluginTypeId, ct))!.HaltId;
            WrittenHaltId = await db.RecordFaultsAsync(
                pluginTypeId, intent, read,
                new Dictionary<string, RollFaultEntry>
                {
                    [FaultKeyOf("replica-c")] = new(1, 1, "boom", "replica-c"),
                },
                Guid.NewGuid(), "replica-c failed", "replica-c", ct);
            return await db.RetryAsync(pluginTypeId, intentId, shownHaltId, actor, ct);
        }

        public Task<bool> GiveUpAsync(string pluginTypeId, Guid intentId, string actor, CancellationToken ct)
            => db.GiveUpAsync(pluginTypeId, intentId, actor, ct);
    }
}
