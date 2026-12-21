using System.Globalization;
using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class RollTableTests
{
    private const string V = "2.6.0";
    private const string Old = "2.5.0";
    private const string Peer = "reeve-backend-0";
    private const string Self = "reeve-backend-1";
    private const string Peer2 = "reeve-backend-2";
    private static readonly Guid Intent = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Turn = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly Guid Halt = Guid.Parse("40000000-0000-0000-0000-000000000004");
    private static readonly Guid SelfInc = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid PeerInc = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid Peer2Inc = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset T0 = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly PluginRollOptions Options = new();

    private static ReplicaTypeReport Report(
        string replica, Guid incarnation, ReplicaTypeState state, string? version, long sequence = 10,
        SafeModeCause safeMode = SafeModeCause.Off, params FaultOccurrences[] occurrences) =>
        new(replica, "zwave", incarnation, sequence, state, version, safeMode, occurrences);

    private static TypeRuntimeState Own(ReplicaTypeState state, string? version) =>
        new("zwave", state, version, SafeModeCause.Off, []);

    private static PluginRollRow ReleasedRow => new()
    {
        IntentId = Intent,
        TurnId = Turn,
        TargetVersion = V,
        SinceRelease = TimeSpan.FromSeconds(5),
    };

    private static RollFacts Walk => new()
    {
        IntentId = Intent,
        TargetVersion = V,
        SelfId = Self,
        SelfIncarnation = SelfInc,
        Stopping = false,
        Row = ReleasedRow,
        Census = [new(Peer, PeerInc), new(Self, SelfInc)],
        Own = Own(ReplicaTypeState.LoadedAt, Old),
        Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, Old) },
        FaultWrite = RollFaultWriteResult.NothingToWrite,
        ActiveSilos = 2,
    };

    private static RollFacts AtTarget => Walk with
    {
        Own = Own(ReplicaTypeState.LoadedAt, V),
        Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, V) },
    };

    private static RollMemory.Entry Fresh() => new RollMemory().Scope(Intent, Turn, null, CancellationToken.None);

    private static RollMemory.Entry AskedBefore(RollFacts facts)
    {
        var memory = Fresh();
        memory.MarkAsked(facts with
        {
            Reports = facts.Reports!.ToDictionary(r => r.Key, r => r.Value is null ? null : r.Value with { Sequence = r.Value.Sequence - 1 }),
        }, T0);
        return memory;
    }

    private static RollStep Decide(RollFacts facts, RollMemory.Entry? memory = null, DateTimeOffset? now = null) =>
        RollTable.Decide(facts, memory ?? Fresh(), now ?? T0, Options);

    private static RollStep.Working Working(RollStep step) => step.Should().BeOfType<RollStep.Working>().Subject;

    private static RollStep.Working SendsNothing(RollStep step)
    {
        var working = Working(step);
        working.SendTurnTo.Should().BeNull();
        working.Nudge.Should().BeFalse();
        return working;
    }

    private static RollStep.Failed Failed(RollStep step) => step.Should().BeOfType<RollStep.Failed>().Subject;

    private static RollFacts GivenUp(RollFacts facts) => facts with
    {
        Row = facts.Row! with { GivenUp = true, GivenUpBy = "alice", GivenUpAtUtc = T0, Outcome = "succeeded", ReplicaId = Peer },
    };

    private static PluginRollRow HaltedRow(string reason = "failed at 2.6.0: boom") => ReleasedRow with
    {
        ReplicaId = Peer,
        Outcome = "failed",
        Halted = true,
        HaltedReplicaId = Peer,
        HaltedReason = reason,
        HaltId = Halt,
        ShownHaltId = Halt,
    };

    private static PluginRollRow ExpiredUnreleasedRow => ReleasedRow with
    {
        ReplicaId = Peer,
        SinceRelease = null,
        Age = TimeSpan.FromSeconds(95),
        Halted = true,
        HaltedReplicaId = Peer,
        ShownHaltId = Turn,
    };

    [Fact]
    public void A_stopping_replica_sends_nothing_and_says_so() =>
        SendsNothing(Decide(Walk with { Stopping = true })).Detail.Should().Contain("stopping");

    [Fact]
    public void A_row_that_cannot_be_read_sends_nothing_and_is_never_done()
    {
        var facts = AtTarget with { RowFault = "connection refused" };

        SendsNothing(Decide(facts, AskedBefore(facts))).Detail.Should().Contain("connection refused");
        SendsNothing(Decide(AtTarget with { Row = null }, AskedBefore(AtTarget)));
    }

    [Fact]
    public void Another_intents_row_that_cannot_be_adopted_sends_nothing_and_names_that_intent()
    {
        var facts = Walk with { Row = ReleasedRow with { IntentId = Other }, OwnedByAnother = $"{Other}: that update is still open" };

        var working = SendsNothing(Decide(facts));

        working.Detail.Should().Contain(Other.ToString()).And.Contain("that update is still open");
    }

    public static TheoryData<string> OtherIntentsTurnStates() => ["live", "expired inside the fence bound", "released"];

    [Theory]
    [MemberData(nameof(OtherIntentsTurnStates))]
    public void Row_3_holds_whatever_the_other_intents_turn_state(string state)
    {
        var row = state switch
        {
            "live" => ReleasedRow with { IntentId = Other, ReplicaId = Peer, SinceRelease = null, Live = true, Age = TimeSpan.FromSeconds(4) },
            "released" => ReleasedRow with { IntentId = Other, ReplicaId = Peer, Outcome = "succeeded" },
            _ => ExpiredUnreleasedRow with { IntentId = Other, FenceMayStand = true },
        };

        var working = SendsNothing(Decide(Walk with { Row = row, OwnedByAnother = $"{Other}: that update is still open" }));

        working.Detail.Should().Contain(Other.ToString());
        working.Lag.Hint.Should().Be(RollFixHint.Waiting);
    }

    [Fact]
    public void A_row_read_as_another_intents_is_held_even_without_a_reason() =>
        SendsNothing(Decide(Walk with { Row = ReleasedRow with { IntentId = Other } })).Detail.Should().Contain(Other.ToString());

    [Fact]
    public void A_given_up_row_fails_with_who_and_when_and_clears_the_lag()
    {
        var facts = Walk with { Row = HaltedRow() with { GivenUp = true, GivenUpBy = "alice", GivenUpAtUtc = T0 } };

        var detail = Failed(Decide(facts)).Detail;

        detail.Should().Contain("alice").And.Contain(T0.ToString("u", CultureInfo.InvariantCulture))
            .And.Contain(Peer).And.Contain("boom").And.Contain($"committed at {V}");
    }

    [Fact]
    public void Give_up_wins_over_a_failing_pin_commit_and_says_the_pin_is_not_committed_and_why()
    {
        var detail = Failed(Decide(GivenUp(Walk) with { PinCommitError = "deadlock detected" })).Detail;

        detail.Should().Contain("not committed").And.Contain("deadlock detected");
        detail.Should().NotContain($"committed at {V}");
    }

    public static TheoryData<string> FaultsGiveUpWinsOver() => ["own read", "report read", "fault write", "census"];

    [Theory]
    [MemberData(nameof(FaultsGiveUpWinsOver))]
    public void Give_up_wins_over_the_state_read_the_report_read_and_the_fault_write(string fault)
    {
        var facts = GivenUp(Walk);
        facts = fault switch
        {
            "own read" => facts with { Own = null, OwnFault = "registry locked" },
            "report read" => facts with { Reports = null, ReportFault = "store gone" },
            "fault write" => facts with { FaultWrite = RollFaultWriteResult.Threw("write timed out") },
            _ => facts with { Census = null, CensusFault = "membership unreadable" },
        };

        Failed(Decide(facts)).Detail.Should().Contain("alice");
    }

    public static TheoryData<string> UnreadableFleets() => ["split", "census fault"];

    [Theory]
    [MemberData(nameof(UnreadableFleets))]
    public void Give_up_wins_over_a_split_and_says_which_replicas_run_the_target_could_not_be_read(string cause)
    {
        var facts = GivenUp(AtTarget);
        facts = cause == "split"
            ? facts with { Split = new HostBuildSplit("builds differ") }
            : facts with { Census = null, CensusFault = "membership unreadable" };

        var detail = Failed(Decide(facts)).Detail;

        detail.Should().Contain($"which replicas run {V} could not be read");
        detail.Should().NotContain(Peer + ",").And.NotContain($"replicas {Peer}");
    }

    [Fact]
    public void Give_up_names_the_replicas_that_report_the_target()
    {
        var facts = GivenUp(Walk with
        {
            Census = [new(Peer, PeerInc), new(Peer2, Peer2Inc), new(Self, SelfInc)],
            Reports = new Dictionary<string, ReplicaTypeReport?>
            {
                [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, V),
                [Peer2] = Report(Peer2, Peer2Inc, ReplicaTypeState.LoadedAt, Old),
            },
            Own = Own(ReplicaTypeState.RegisteredAtNothingRunning, V),
            ActiveSilos = 3,
        });

        Failed(Decide(facts)).Detail.Should().Contain($"replicas {Peer}, {Self} report {V}");
    }

    [Fact]
    public void Give_up_does_not_count_a_replica_in_safe_mode_as_running_the_target()
    {
        var facts = GivenUp(Walk with
        {
            Reports = new Dictionary<string, ReplicaTypeReport?>
            {
                [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, V, safeMode: SafeModeCause.Manual),
            },
        });

        Failed(Decide(facts)).Detail.Should().Contain($"no replica reports {V}");
    }

    [Fact]
    public void Give_up_before_the_first_turn_says_so()
    {
        var facts = Walk with { Row = ReleasedRow with { GivenUp = true, GivenUpBy = "alice", GivenUpAtUtc = T0 } };

        Failed(Decide(facts)).Detail.Should().Contain("before its first turn");
    }

    public static TheoryData<string, string> EachFault() => new()
    {
        { "pin commit", "pin-err" },
        { "consensus read fault", "builds-unreadable" },
        { "census fault", "census-err" },
        { "silos fault", "the backend cluster is not readable: silos-err" },
        { "silos not counted", "its active silos were not counted" },
        { "empty census", "census is empty" },
        { "own read", "own-err" },
        { "report read", "report-err" },
        { "fault write threw", "write-err" },
    };

    [Theory]
    [MemberData(nameof(EachFault))]
    public void Each_fault_sends_nothing_and_is_never_done(string fault, string named)
    {
        var facts = fault switch
        {
            "pin commit" => AtTarget with { PinCommitError = "pin-err" },
            "consensus read fault" => AtTarget with { Split = new HostBuildSplit("builds-unreadable", IsReadFault: true) },
            "census fault" => AtTarget with { Census = null, CensusFault = "census-err" },
            "silos fault" => AtTarget with { ActiveSilos = null, SilosFault = "silos-err" },
            "silos not counted" => AtTarget with { ActiveSilos = null },
            "empty census" => AtTarget with { Census = [], Reports = new Dictionary<string, ReplicaTypeReport?>() },
            "own read" => AtTarget with { Own = null, OwnFault = "own-err" },
            "report read" => AtTarget with { Reports = null, ReportFault = "report-err" },
            _ => AtTarget with { FaultWrite = RollFaultWriteResult.Threw("write-err") },
        };

        var working = SendsNothing(Decide(facts, AskedBefore(AtTarget)));

        working.Detail.Should().Contain(named);
    }

    [Fact]
    public void A_halt_still_shows_while_the_backend_cluster_cannot_be_read()
    {
        var working = SendsNothing(Decide(AtTarget with { Row = HaltedRow(), ActiveSilos = null, SilosFault = "silos-err" }));

        working.Detail.Should().Contain("halted").And.NotContain("backend cluster");
    }

    [Fact]
    public void A_running_turn_still_shows_while_the_backend_cluster_cannot_be_read()
    {
        var working = Decide(Walk with { Row = Walk.Row! with { Live = true, Age = TimeSpan.FromSeconds(3), SinceRelease = null }, ActiveSilos = null, SilosFault = "silos-err" });

        working.Should().BeOfType<RollStep.Working>().Which.Detail.Should().Contain("turn").And.NotContain("backend cluster");
    }

    [Fact]
    public void A_backend_cluster_that_cannot_be_read_waits_with_its_own_hint()
    {
        var working = SendsNothing(Decide(AtTarget with { ActiveSilos = null, SilosFault = "silos-err" }));

        working.Lag.Hint.Should().Be(RollFixHint.WaitingBackendCluster);
    }

    [Fact]
    public void A_split_read_fault_is_a_fault_not_a_split()
    {
        var working = SendsNothing(Decide(Walk with { Split = new HostBuildSplit("builds-unreadable", IsReadFault: true) }));

        working.Detail.Should().Contain("could not be read").And.NotContain("different host builds");
    }

    [Fact]
    public void A_fault_write_that_matched_nothing_sends_nothing_and_decides_again() =>
        SendsNothing(Decide(Walk with { FaultWrite = RollFaultWriteResult.NoMatch })).Detail.Should().Contain("halt changed");

    [Fact]
    public void A_split_fleet_sends_nothing() =>
        SendsNothing(Decide(Walk with { Split = new HostBuildSplit("builds differ") })).Detail
            .Should().Contain("different host builds");

    [Fact]
    public void A_written_halt_sends_nothing_and_names_the_replica_the_reason_the_extra_faults_and_the_halt_id()
    {
        var row = HaltedRow() with
        {
            HaltedFaults = new Dictionary<string, RollFaultEntry>
            {
                ["k1"] = new(5, 1, "boom", Peer),
                ["k2"] = new(3, 1, "restore threw", Self),
                ["k3"] = new(4, 2, "start failed", Peer2),
            },
        };

        var working = SendsNothing(Decide(Walk with { Row = row }));

        working.Detail.Should().Contain($"halted: {Peer}").And.Contain("boom").And.Contain("2 more faults")
            .And.Contain(Halt.ToString());
        working.Lag.Should().Be(new RollLag(Peer, Halt, RollFixHint.Halted));
    }

    [Fact]
    public void A_halt_from_a_turn_counts_every_listed_fault_as_more()
    {
        var row = HaltedRow("activation failed: timeout") with
        {
            HaltedFaults = new Dictionary<string, RollFaultEntry> { ["k1"] = new(5, 1, "boom", Peer) },
        };

        SendsNothing(Decide(Walk with { Row = row })).Detail.Should().Contain("1 more fault");
    }

    [Fact]
    public void An_expired_unreleased_row_is_halted_on_its_holder_with_its_turn_id_as_the_halt_id()
    {
        var working = SendsNothing(Decide(Walk with { Row = ExpiredUnreleasedRow }));

        working.Detail.Should().Contain($"halted: {Peer}").And.Contain("did not finish").And.Contain(Turn.ToString());
        working.Lag.Replica.Should().Be(Peer);
        working.Lag.HaltId.Should().Be(Turn);
    }

    [Fact]
    public void A_halt_written_while_a_turn_is_live_reads_halted()
    {
        var row = HaltedRow() with { SinceRelease = null, Live = true, Age = TimeSpan.FromSeconds(12) };

        var working = SendsNothing(Decide(Walk with { Row = row }));

        working.Detail.Should().StartWith("halted:");
        working.Lag.Hint.Should().Be(RollFixHint.Halted, "the turn beside the halt is still running");
    }

    [Fact]
    public void A_reported_failure_halts_even_while_other_replicas_lag()
    {
        var facts = Walk with
        {
            Census = [new(Peer, PeerInc), new(Peer2, Peer2Inc), new(Self, SelfInc)],
            Reports = new Dictionary<string, ReplicaTypeReport?>
            {
                [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, Old),
                [Peer2] = null,
            },
            Row = HaltedRow("activation failed: boom"),
            ActiveSilos = 3,
        };

        SendsNothing(Decide(facts)).Detail.Should().Contain("activation failed: boom");
    }

    [Fact]
    public void A_halt_that_did_not_finish_hints_to_restart_the_replica()
    {
        Working(Decide(Walk with { Row = ExpiredUnreleasedRow })).Lag.Hint.Should().Be(RollFixHint.HaltedDidNotFinish);
        Working(Decide(Walk with { Row = HaltedRow("did not finish in its lease (then: succeeded)") }))
            .Lag.Hint.Should().Be(RollFixHint.Halted, "a late release finished its turn, so nothing holds the replica");
    }

    public static TheoryData<string> RefusalCodes() =>
        ["declaration_mismatch", "assembly_not_loadable", "type_not_found", "factory_failed", "preflight_host_type_missing", "plugin_failed", "response_too_large", "malformed_response"];

    [Theory]
    [MemberData(nameof(RefusalCodes))]
    public void A_halt_whose_fault_is_a_refusal_of_the_build_hints_that_retry_cannot_help(string code)
    {
        var faults = new Dictionary<string, RollFaultEntry>
        {
            ["k0"] = new(4, 1, "boom", Self),
            ["k1"] = new(9, 3, $"{code}: The plugin 'zwave' {V} does not match its manifest.", Peer),
        };

        Working(Decide(Walk with { Row = HaltedRow() with { HaltedFaults = faults } })).Lag.Hint
            .Should().Be(RollFixHint.HaltedBuildRefused);
    }

    [Fact]
    public void A_refused_build_wins_over_a_repeated_fault_and_over_a_turn_that_did_not_finish()
    {
        var faults = new Dictionary<string, RollFaultEntry> { ["k1"] = new(9, 3, "declaration_mismatch: differs", Peer) };
        var acknowledged = new Dictionary<string, long> { ["k1"] = 4 };

        Working(Decide(Walk with { Row = HaltedRow() with { HaltedFaults = faults, Acknowledged = acknowledged } })).Lag.Hint
            .Should().Be(RollFixHint.HaltedBuildRefused);
        Working(Decide(Walk with { Row = ExpiredUnreleasedRow with { HaltedFaults = faults } })).Lag.Hint
            .Should().Be(RollFixHint.HaltedBuildRefused);
    }

    [Theory]
    [InlineData("boom")]
    [InlineData("pool_not_running: the pool is down")]
    [InlineData("the declaration_mismatch: is quoted in the middle")]
    public void A_halt_whose_faults_are_not_a_refusal_of_the_build_keeps_the_hint_it_had(string reason)
    {
        var faults = new Dictionary<string, RollFaultEntry> { ["k1"] = new(9, 3, reason, Peer) };

        Working(Decide(Walk with { Row = HaltedRow() with { HaltedFaults = faults } })).Lag.Hint.Should().Be(RollFixHint.Halted);
    }

    private static RollFacts RefusedGivenUp(RollFacts facts, params (string Replica, string Reason)[] refusals) =>
        facts with
        {
            Row = facts.Row! with
            {
                Halted = true,
                HaltedReplicaId = refusals[0].Replica,
                HaltedFaults = refusals
                    .Select((r, i) => (Key: $"k{i}", Entry: new RollFaultEntry(9, 3, r.Reason, r.Replica)))
                    .ToDictionary(r => r.Key, r => r.Entry),
            },
        };

    [Fact]
    public void Give_up_after_a_refused_build_names_the_replicas_and_codes_that_refused_it_and_to_install_the_version_before()
    {
        var facts = RefusedGivenUp(
            GivenUp(AtTarget), (Peer, "declaration_mismatch: differs"), (Self, "factory_failed: threw"));

        var detail = Failed(Decide(facts)).Detail;

        detail.Should().Contain($"the pool refused the build of {V} on replicas {Peer} (declaration_mismatch), {Self} (factory_failed)")
            .And.EndWith($"install the version the type had before {V}");
        detail.Should().NotContain("within minutes").And.NotContain("no replica runs").And.NotContain("keep the code")
            .And.NotContain("the others").And.NotContain("fleet is mixed");
    }

    [Fact]
    public void Give_up_after_a_refused_build_says_the_same_whether_or_not_the_pin_is_committed()
    {
        var facts = RefusedGivenUp(GivenUp(AtTarget), (Peer, "factory_failed: threw"));

        var committed = Failed(Decide(facts)).Detail;
        var notCommitted = Failed(Decide(facts with { PinCommitError = "deadlock detected" })).Detail;

        committed.Should().Contain($"committed at {V}").And.EndWith($"install the version the type had before {V}");
        notCommitted.Should().Contain("not committed: deadlock detected").And.EndWith($"install the version the type had before {V}");
        notCommitted.Should().NotContain("the others");
    }

    [Fact]
    public void Give_up_names_each_replica_once_with_every_code_it_refused_with()
    {
        var facts = RefusedGivenUp(
            GivenUp(AtTarget), (Peer, "factory_failed: threw"), (Peer, "declaration_mismatch: differs"));

        Failed(Decide(facts)).Detail.Should().Contain($"on replicas {Peer} (declaration_mismatch, factory_failed);");
    }

    [Fact]
    public void Give_up_after_a_retry_cleared_the_faults_promises_no_move_of_the_other_replicas()
    {
        var detail = Failed(Decide(GivenUp(AtTarget))).Detail;

        detail.Should().Contain($"replicas {Peer}, {Self} report {V}");
        detail.Should().NotContain("within minutes").And.NotContain("the others").And.NotContain("fleet is mixed");
    }

    [Fact]
    public void Give_up_with_the_pin_not_committed_promises_nothing_of_the_other_replicas()
    {
        var detail = Failed(Decide(GivenUp(Walk) with { PinCommitError = "deadlock detected" })).Detail;

        detail.Should().EndWith($"no replica reports {V}");
    }

    [Fact]
    public void A_halt_on_a_fault_acknowledged_before_hints_the_three_ways_on()
    {
        var faults = new Dictionary<string, RollFaultEntry> { ["k1"] = new(9, 3, "boom", Peer) };

        Working(Decide(Walk with { Row = HaltedRow() with { HaltedFaults = faults, Acknowledged = new Dictionary<string, long> { ["k1"] = 4 } } }))
            .Lag.Hint.Should().Be(RollFixHint.HaltedRepeatingFault);
        Working(Decide(Walk with { Row = HaltedRow() with { HaltedFaults = faults, Acknowledged = new Dictionary<string, long> { ["k0"] = 4 } } }))
            .Lag.Hint.Should().Be(RollFixHint.Halted);
    }

    [Fact]
    public void A_live_claim_sends_nothing_and_names_its_holder_and_age()
    {
        var row = ReleasedRow with { ReplicaId = Peer, SinceRelease = null, Live = true, Age = TimeSpan.FromSeconds(42) };

        var working = SendsNothing(Decide(Walk with { Row = row }));

        working.Detail.Should().Contain($"{Peer}'s turn").And.Contain("42s");
        working.Lag.Replica.Should().Be(Peer);
    }

    [Fact]
    public void A_census_below_the_active_silos_sends_no_turn_and_answers_no_done()
    {
        SendsNothing(Decide(Walk with { ActiveSilos = 3 })).Detail.Should().Contain("waiting for the fleet: 2 of 3");
        SendsNothing(Decide(AtTarget with { ActiveSilos = 3 }, AskedBefore(AtTarget)));
    }

    [Fact]
    public void A_census_at_the_active_silos_goes_on() =>
        Working(Decide(Walk with { ActiveSilos = 2 })).SendTurnTo.Should().Be(Peer);

    [Fact]
    public void One_active_silo_with_self_walks()
    {
        var facts = Walk with
        {
            Census = [new(Self, SelfInc)],
            Reports = new Dictionary<string, ReplicaTypeReport?>(),
            ActiveSilos = 1,
        };

        Working(Decide(facts)).SendTurnTo.Should().Be(Self);
    }

    [Fact]
    public void Done_is_not_answered_on_the_call_where_its_conditions_first_hold()
    {
        var working = Working(Decide(AtTarget));

        working.Nudge.Should().BeTrue();
        working.SendTurnTo.Should().BeNull();
    }

    [Fact]
    public void The_ask_nudges_and_marks_every_census_peer()
    {
        var facts = AtTarget with
        {
            Census = [new(Peer, PeerInc), new(Peer2, Peer2Inc), new(Self, SelfInc)],
            Reports = new Dictionary<string, ReplicaTypeReport?>
            {
                [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, V, sequence: 10),
                [Peer2] = Report(Peer2, Peer2Inc, ReplicaTypeState.RegisteredAtNothingRunning, V, sequence: 7),
            },
            ActiveSilos = 3,
        };
        var memory = Fresh();

        Working(Decide(facts, memory)).Nudge.Should().BeTrue();
        memory.MarkAsked(facts, T0);

        memory.AskMarks.Should().BeEquivalentTo(new Dictionary<(string, Guid), long>
        {
            [(Peer, PeerInc)] = 10,
            [(Peer2, Peer2Inc)] = 7,
        });
        memory.LastNudge.Should().Be(T0);
    }

    [Fact]
    public void Done_comes_once_every_census_peer_reported_above_its_mark_and_still_meets_every_condition()
    {
        var memory = Fresh();
        memory.MarkAsked(AtTarget, T0);

        SendsNothing(Decide(AtTarget, memory, T0.AddSeconds(1))).Detail.Should().Contain($"fresh reports from {Peer}");

        var answered = AtTarget with
        {
            Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, V, sequence: 11) },
        };
        Decide(answered, memory, T0.AddSeconds(2)).Should().BeOfType<RollStep.Done>();
    }

    [Fact]
    public void A_fresh_report_that_lags_answers_otherwise()
    {
        var memory = AskedBefore(AtTarget);
        var lagging = AtTarget with
        {
            Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer] = Report(Peer, PeerInc, ReplicaTypeState.Mixed, V, sequence: 11) },
        };

        Working(Decide(lagging, memory, T0.AddSeconds(1))).SendTurnTo.Should().Be(Peer);
    }

    [Fact]
    public void A_fresh_report_with_an_unacknowledged_fault_answers_otherwise()
    {
        var memory = AskedBefore(AtTarget);
        var fault = new FaultOccurrences(
            new OccurrenceKey(Peer, PeerInc, new FaultSubject.Instance(Guid.NewGuid()), V), "zwave", 1, 3, 1, "restore threw", T0);
        var faulted = AtTarget with
        {
            Reports = new Dictionary<string, ReplicaTypeReport?>
            {
                [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, V, 11, SafeModeCause.Off, fault),
            },
        };

        var working = SendsNothing(Decide(faulted, memory, T0.AddSeconds(1)));

        working.Detail.Should().Contain(Peer).And.Contain("restore threw");
        Decide(faulted with { Row = ReleasedRow with { Acknowledged = new Dictionary<string, long> { [RollFaultKey.Of(fault.Key)] = 3 } } },
            memory, T0.AddSeconds(1)).Should().BeOfType<RollStep.Done>();
    }

    [Fact]
    public void A_peer_that_has_not_answered_is_named_and_re_nudged_after_nudge_retry_not_before()
    {
        var memory = Fresh();
        memory.MarkAsked(AtTarget, T0);

        var before = SendsNothing(Decide(AtTarget, memory, T0 + Options.NudgeRetry - TimeSpan.FromSeconds(1)));
        var after = Working(Decide(AtTarget, memory, T0 + Options.NudgeRetry));

        before.Detail.Should().Contain(Peer);
        after.Nudge.Should().BeTrue();
        after.Detail.Should().Contain(Peer);
    }

    [Fact]
    public void A_peer_that_restarted_after_the_ask_is_marked_at_the_next_nudge()
    {
        var memory = Fresh();
        memory.MarkAsked(AtTarget, T0);
        var newInc = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
        var restarted = AtTarget with
        {
            Census = [new(Peer, newInc), new(Self, SelfInc)],
            Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer] = Report(Peer, newInc, ReplicaTypeState.LoadedAt, V, sequence: 3) },
        };

        SendsNothing(Decide(restarted, memory, T0.AddSeconds(5))).Detail.Should().Contain(Peer);
        var nudge = Working(Decide(restarted, memory, T0 + Options.NudgeRetry));
        nudge.Nudge.Should().BeTrue();
        memory.MarkAsked(restarted, T0 + Options.NudgeRetry);
        memory.AskMarks.Should().Contain(new KeyValuePair<(string, Guid), long>((Peer, newInc), 3));

        var answered = restarted with
        {
            Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer] = Report(Peer, newInc, ReplicaTypeState.LoadedAt, V, sequence: 4) },
        };
        Decide(answered, memory, T0 + Options.NudgeRetry + TimeSpan.FromSeconds(1)).Should().BeOfType<RollStep.Done>();
    }

    [Fact]
    public void A_single_replica_is_asked_once_then_done()
    {
        var facts = AtTarget with
        {
            Census = [new(Self, SelfInc)],
            Reports = new Dictionary<string, ReplicaTypeReport?>(),
            ActiveSilos = 1,
        };
        var memory = Fresh();

        Working(Decide(facts, memory)).Nudge.Should().BeTrue();
        memory.MarkAsked(facts, T0);

        Decide(facts, memory, T0.AddSeconds(1)).Should().BeOfType<RollStep.Done>();
    }

    [Fact]
    public void The_head_is_the_first_laggard_peers_by_id_then_self()
    {
        var facts = Walk with
        {
            Census = [new(Peer2, Peer2Inc), new(Self, SelfInc), new(Peer, PeerInc)],
            Reports = new Dictionary<string, ReplicaTypeReport?>
            {
                [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, V),
                [Peer2] = Report(Peer2, Peer2Inc, ReplicaTypeState.Starting, null),
            },
            ActiveSilos = 3,
        };

        RollTable.Laggards(facts).Should().Equal(Peer2, Self);
        var working = Working(Decide(facts));
        working.SendTurnTo.Should().Be(Peer2);
        working.Detail.Should().Contain($"waiting for {Peer2}");
        working.Lag.Should().Be(new RollLag(Peer2, null, RollFixHint.Waiting));

        var bothLag = facts with
        {
            Reports = new Dictionary<string, ReplicaTypeReport?>
            {
                [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, Old),
                [Peer2] = Report(Peer2, Peer2Inc, ReplicaTypeState.Starting, null),
            },
        };
        RollTable.Laggards(bothLag).Should().Equal(Peer, Peer2, Self);
    }

    [Fact]
    public void The_head_is_sent_one_turn_and_not_again_within_nudge_retry()
    {
        var memory = Fresh();
        Working(Decide(Walk, memory)).SendTurnTo.Should().Be(Peer);
        memory.MarkSent(Peer, T0);

        var within = SendsNothing(Decide(Walk, memory, T0 + Options.NudgeRetry - TimeSpan.FromSeconds(1)));
        var after = Working(Decide(Walk, memory, T0 + Options.NudgeRetry));

        within.Detail.Should().Contain($"waiting for {Peer}");
        after.SendTurnTo.Should().Be(Peer);
    }

    [Fact]
    public void A_head_whose_last_turn_did_not_run_is_re_sent_once_its_release_is_nudge_retry_old_and_the_detail_quotes_why()
    {
        var facts = Walk with
        {
            Row = ReleasedRow with
            {
                ReplicaId = Peer, Outcome = "did_not_run", OutcomeReason = "not ready: the manifest is invalid",
                SinceRelease = Options.NudgeRetry - TimeSpan.FromSeconds(1),
            },
        };

        var working = Working(Decide(facts));

        working.SendTurnTo.Should().BeNull("the turn that did not run was released less than a nudge retry ago");
        working.Detail.Should().Contain($"{Peer} did not run its turn").And.Contain("not ready: the manifest is invalid");
        Working(Decide(facts with { Row = facts.Row! with { SinceRelease = Options.NudgeRetry } })).SendTurnTo
            .Should().Be(Peer);
        var another = Working(Decide(facts with { Row = facts.Row! with { ReplicaId = Self } }));
        another.Detail.Should().Be($"waiting for {Peer}", "another replica's turn says nothing about the head");
        another.SendTurnTo.Should().Be(Peer);
    }

    [Fact]
    public void A_head_sent_turns_for_the_turn_budget_without_starting_one_has_not_started()
    {
        var memory = Fresh();
        memory.MarkSent(Peer, T0);

        Working(Decide(Walk, memory, T0 + Options.TurnBudget - TimeSpan.FromSeconds(1))).Detail
            .Should().NotContain("has not started");
        var late = Working(Decide(Walk, memory, T0 + Options.TurnBudget));

        late.Detail.Should().Contain($"{Peer} has not started its turn");
        late.SendTurnTo.Should().Be(Peer);
    }

    [Fact]
    public void This_replica_is_sent_its_turn_last()
    {
        Working(Decide(Walk)).SendTurnTo.Should().Be(Peer);

        var peerDone = Walk with
        {
            Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer] = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, V) },
        };
        Working(Decide(peerDone)).SendTurnTo.Should().Be(Self);
    }

    [Fact]
    public void A_replica_in_safe_mode_is_never_the_head()
    {
        var facts = Walk with
        {
            Reports = new Dictionary<string, ReplicaTypeReport?>
            {
                [Peer] = Report(Peer, PeerInc, ReplicaTypeState.NotRegistered, null, safeMode: SafeModeCause.Manual),
            },
        };

        RollTable.Laggards(facts).Should().Equal(Self);
        Working(Decide(facts)).SendTurnTo.Should().Be(Self);
    }

    [Fact]
    public void A_booting_head_that_never_starts_shows_has_not_started()
    {
        var facts = Walk with
        {
            Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer] = Report(Peer, PeerInc, ReplicaTypeState.Booting, null) },
        };
        var memory = Fresh();
        memory.MarkSent(Peer, T0);

        var working = Working(Decide(facts, memory, T0 + Options.TurnBudget));

        working.Detail.Should().Contain($"{Peer} has not started its turn");
        working.SendTurnTo.Should().Be(Peer);
    }

    [Fact]
    public void A_head_without_a_report_is_sent_a_turn() =>
        Working(Decide(Walk with { Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer] = null } }))
            .SendTurnTo.Should().Be(Peer);

    [Fact]
    public void A_crashed_pods_stale_entry_is_the_head_until_it_leaves_the_census()
    {
        var withCrashed = Walk with
        {
            Census = [new(Peer, PeerInc), new(Peer2, Peer2Inc), new(Self, SelfInc)],
            Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer2] = Report(Peer2, Peer2Inc, ReplicaTypeState.LoadedAt, Old) },
            ActiveSilos = 2,
        };
        var gone = withCrashed with { Census = [new(Peer2, Peer2Inc), new(Self, SelfInc)] };

        Working(Decide(withCrashed)).SendTurnTo.Should().Be(Peer);
        Working(Decide(gone)).SendTurnTo.Should().Be(Peer2);
    }

    private static RollFacts Apply(int row, RollFacts facts) => row switch
    {
        1 => facts with { Stopping = true },
        2 => facts with { RowFault = "row-fault" },
        3 => facts with { OwnedByAnother = $"{Other}: still open" },
        4 => facts with { Row = facts.Row! with { GivenUp = true, GivenUpBy = "alice", GivenUpAtUtc = T0 } },
        5 => facts with { PinCommitError = "pin-err" },
        6 => facts with { FaultWrite = RollFaultWriteResult.NoMatch },
        7 => facts with { Split = new HostBuildSplit("builds differ") },
        8 => facts with { Row = facts.Row! with { Halted = true, HaltedReplicaId = Peer, HaltedReason = "boom", HaltId = Halt, ShownHaltId = Halt } },
        9 => facts with { Row = facts.Row! with { ReplicaId = Peer, SinceRelease = null, Live = true, Age = TimeSpan.FromSeconds(3) } },
        10 => facts with { ActiveSilos = 3 },
        _ => facts,
    };

    private static int RowOf(RollStep step) => step switch
    {
        RollStep.Done => 11,
        RollStep.Failed => 4,
        RollStep.Working { SendTurnTo: not null } => 13,
        RollStep.Working { Nudge: true } => 12,
        RollStep.Working w when w.Detail.Contains("stopping") => 1,
        RollStep.Working w when w.Detail.Contains("row-fault") => 2,
        RollStep.Working w when w.Detail.Contains("belongs to update") => 3,
        RollStep.Working w when w.Detail.Contains("pin-err") => 5,
        RollStep.Working w when w.Detail.Contains("halt changed") => 6,
        RollStep.Working w when w.Detail.Contains("different host builds") => 7,
        RollStep.Working w when w.Detail.StartsWith("halted:", StringComparison.Ordinal) => 8,
        RollStep.Working w when w.Detail.Contains("'s turn,") => 9,
        RollStep.Working w when w.Detail.Contains("waiting for the fleet") => 10,
        RollStep.Working w when w.Detail.Contains("fresh reports") => 12,
        _ => 0,
    };

    public static TheoryData<int> Rows() => [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

    [Theory]
    [MemberData(nameof(Rows))]
    public void Rows_decide_in_order(int row)
    {
        var both = Apply(row, Apply(row + 1, AtTarget));

        RowOf(Decide(both, AskedBefore(AtTarget))).Should().Be(row);
        RowOf(Decide(Apply(row + 1, AtTarget), AskedBefore(AtTarget))).Should().Be(row + 1, "each row matches on its own");
    }

    public static TheoryData<int> WorkingRows() => [1, 2, 3, 5, 6, 7, 8, 9, 10, 12, 13];

    [Theory]
    [MemberData(nameof(WorkingRows))]
    public void Every_working_row_raises_the_lag(int row)
    {
        var facts = row switch
        {
            12 => AtTarget,
            13 => Walk,
            _ => Apply(row, AtTarget),
        };

        var working = Working(Decide(facts, row == 12 ? Fresh() : AskedBefore(AtTarget)));

        RowOf(working).Should().Be(row);
        working.Lag.Should().NotBeNull();
        working.Lag.Hint.Should().Be(row switch
        {
            7 => RollFixHint.WaitingHostRollout,
            8 => RollFixHint.Halted,
            10 => RollFixHint.WaitingFleet,
            _ => RollFixHint.Waiting,
        });
    }

    public static TheoryData<string> MissingReads() => ["row", "census", "empty census", "own", "reports"];

    [Theory]
    [MemberData(nameof(MissingReads))]
    public void Faults_are_computed_only_when_the_row_the_census_the_own_read_and_the_reports_were_read(string missing)
    {
        RollTable.CanComputeFaults(Walk).Should().BeTrue();

        var facts = missing switch
        {
            "row" => Walk with { Row = null, RowFault = "row-fault" },
            "census" => Walk with { Census = null, CensusFault = "census-err" },
            "empty census" => Walk with { Census = [] },
            "own" => Walk with { Own = null, OwnFault = "own-err" },
            _ => Walk with { Reports = null, ReportFault = "report-err" },
        };

        RollTable.CanComputeFaults(facts).Should().BeFalse();
    }

    [Fact]
    public void The_fault_list_reads_the_peers_reports_and_not_a_report_of_this_replica()
    {
        var own = Report(Self, SelfInc, ReplicaTypeState.LoadedAt, Old);
        var peer = Report(Peer, PeerInc, ReplicaTypeState.LoadedAt, Old);
        var facts = Walk with
        {
            Census = [new(Peer, PeerInc), new(Peer2, Peer2Inc), new(Self, SelfInc)],
            Reports = new Dictionary<string, ReplicaTypeReport?> { [Peer] = peer, [Peer2] = null, [Self] = own },
        };

        RollTable.PeerReports(facts).Should().Equal(peer);
    }
}
