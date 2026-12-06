using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class RollMemoryTests
{
    private const string Peer = "reeve-backend-0";
    private const string Self = "reeve-backend-1";
    private static readonly Guid Intent = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherIntent = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Turn = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly Guid SelfInc = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid PeerInc = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset T0 = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Retried = T0.AddMinutes(-5);

    private readonly RollMemory _memory = new();
    private readonly CancellationTokenSource _tenure = new();

    private RollMemory.Entry Scope(Guid? intent = null, CancellationToken? tenure = null, Guid? turn = null, DateTimeOffset? retried = null) =>
        _memory.Scope(intent ?? Intent, tenure ?? _tenure.Token, turn ?? Turn, retried ?? Retried);

    private static RollFacts Walk => new()
    {
        IntentId = Intent,
        TargetVersion = "2.6.0",
        SelfId = Self,
        SelfIncarnation = SelfInc,
        Stopping = false,
        Row = new PluginRollRow { IntentId = Intent, TurnId = Turn, TargetVersion = "2.6.0", SinceRelease = TimeSpan.FromSeconds(5) },
        Census = [new(Peer, PeerInc), new(Self, SelfInc)],
        MultiReplica = true,
        Own = new("zwave", ReplicaTypeState.LoadedAt, "2.5.0", SafeModeCause.Off, []),
        Reports = new Dictionary<string, ReplicaTypeReport?>
        {
            [Peer] = new(Peer, "zwave", PeerInc, 10, ReplicaTypeState.LoadedAt, "2.5.0", SafeModeCause.Off, []),
        },
        FaultWrite = RollFaultWriteResult.NothingToWrite,
        FleetSize = 2,
    };

    private static void Remember(RollMemory.Entry entry)
    {
        entry.MarkSent(Peer, T0);
        entry.MarkAsked(Walk, T0);
    }

    private static void ShouldBeEmpty(RollMemory.Entry entry)
    {
        entry.FirstSent.Should().BeEmpty();
        entry.LastSent.Should().BeEmpty();
        entry.AskMarks.Should().BeEmpty();
        entry.LastNudge.Should().BeNull();
    }

    [Fact]
    public void The_same_tenure_turn_and_retry_keep_the_memory()
    {
        Remember(Scope());

        var again = Scope();

        again.FirstSent.Should().ContainKey(Peer);
        again.AskMarks.Should().ContainKey((Peer, PeerInc));
        again.LastNudge.Should().Be(T0);
    }

    [Fact]
    public void Another_tenure_starts_empty()
    {
        Remember(Scope());
        using var next = new CancellationTokenSource();

        ShouldBeEmpty(Scope(tenure: next.Token));
    }

    [Fact]
    public void A_changed_turn_id_starts_empty()
    {
        Remember(Scope());

        ShouldBeEmpty(Scope(turn: Guid.NewGuid()));
    }

    [Fact]
    public void A_changed_retry_starts_empty()
    {
        Remember(Scope());

        ShouldBeEmpty(Scope(retried: T0));
    }

    [Fact]
    public void A_first_retry_starts_empty()
    {
        Remember(_memory.Scope(Intent, _tenure.Token, Turn, null));

        ShouldBeEmpty(_memory.Scope(Intent, _tenure.Token, Turn, Retried));
    }

    [Fact]
    public void Each_update_keeps_its_own_memory()
    {
        Remember(Scope());

        ShouldBeEmpty(Scope(intent: OtherIntent));
        Scope().FirstSent.Should().ContainKey(Peer);
    }

    [Fact]
    public void Done_forgets_the_update()
    {
        Remember(Scope());

        _memory.Forget(Intent);

        ShouldBeEmpty(Scope());
    }

    [Fact]
    public void Nothing_is_marked_sent_until_the_stage_says_so()
    {
        var entry = Scope();

        var first = RollTable.Decide(Walk, entry, T0, new PluginRollOptions());
        var second = RollTable.Decide(Walk, entry, T0.AddSeconds(1), new PluginRollOptions());

        first.Should().BeOfType<RollStep.Working>().Which.SendTurnTo.Should().Be(Peer);
        entry.FirstSent.Should().BeEmpty();
        second.Should().BeOfType<RollStep.Working>().Which.SendTurnTo.Should().Be(Peer);
    }

    [Fact]
    public void A_send_keeps_the_first_time_and_moves_the_last()
    {
        var entry = Scope();

        entry.MarkSent(Peer, T0);
        entry.MarkSent(Peer, T0.AddSeconds(30));

        entry.FirstSent[Peer].Should().Be(T0);
        entry.LastSent[Peer].Should().Be(T0.AddSeconds(30));
    }

    [Fact]
    public void An_ask_keeps_an_existing_mark_and_marks_only_the_unmarked()
    {
        var entry = Scope();
        entry.MarkAsked(Walk, T0);
        var later = Walk with
        {
            Reports = new Dictionary<string, ReplicaTypeReport?>
            {
                [Peer] = Walk.Reports![Peer]! with { Sequence = 12 },
            },
        };
        var noReport = Walk with
        {
            Census = [new(Peer, PeerInc), new("reeve-backend-2", Guid.NewGuid()), new(Self, SelfInc)],
        };

        entry.MarkAsked(later, T0.AddSeconds(30));
        entry.AskMarks[(Peer, PeerInc)].Should().Be(10, "a later ask keeps the mark it already holds");
        entry.MarkAsked(noReport, T0.AddSeconds(60));

        entry.AskMarks.Should().ContainSingle(m => m.Key.ReplicaId == "reeve-backend-2").Which.Value.Should().Be(-1);
        entry.AskMarks.Keys.Should().NotContain(k => k.ReplicaId == Self);
        entry.LastNudge.Should().Be(T0.AddSeconds(60));
    }
}
