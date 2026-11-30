using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationChainFollowerTests
{
    private const string LocalOpt = "local-opt";
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid C = Guid.NewGuid();

    private static ObservationChainFollower Follower() => new(LocalOpt);

    private static bool NothingProducedHere(Guid session, long q) => false;

    private static ObservationStreamEntry Open(Guid session, long id, Guid prior = default, long priorLastQ = 0,
        bool priorClosed = true, string? opt = null) =>
        new(new StreamId(id, 0), ObservationEntryKind.Open, session, 0, string.Empty, string.Empty, 0, ObservationDrop.None, null,
            new ObservationMarker(prior, priorLastQ, priorClosed, opt ?? LocalOpt, 0));

    private static ObservationStreamEntry Close(Guid session, long id, long last) =>
        new(new StreamId(id, 0), ObservationEntryKind.Close, session, 0, string.Empty, string.Empty, 0, ObservationDrop.None, null,
            new ObservationMarker(Guid.Empty, 0, false, string.Empty, last));

    private static ObservationStreamEntry Data(Guid session, long q, long id, ObservationDrop drop = ObservationDrop.None) =>
        new(new StreamId(id, 0), ObservationEntryKind.Data, session, q, "state", $"m{q}", 1_726_531_200_000 + q, drop,
            drop == ObservationDrop.None ? $"{{\"q\":{q}}}" : null, null);

    private static ObservationStreamEntry Unreadable(long id) =>
        new(new StreamId(id, 0), ObservationEntryKind.Data, Guid.Empty, 0, string.Empty, string.Empty, 0, ObservationDrop.None,
            null, null) { Undecodable = true };

    private static ObservationCheckpointRecord Checkpoint(Guid session, long q, long resumeId, bool complete = true) =>
        new(session, q, new StreamId(resumeId, 0), complete, 128, DateTimeOffset.UnixEpoch, "{}");

    private static ObservationChainFollower Following(Guid session, long lastQ)
    {
        var follower = Follower();
        follower.Apply(Open(session, 1), NothingProducedHere);
        for (var q = 1; q <= lastQ; q++) follower.Apply(Data(session, q, 1 + q), NothingProducedHere);
        return follower;
    }

    [Fact]
    public void A_fresh_follower_names_no_session_and_vouches_for_nothing()
    {
        var follower = Follower();

        follower.Position.Should().Be(StreamId.Zero);
        follower.CurrentSession.Should().Be(Guid.Empty);
        follower.LastQ.Should().Be(0);
        follower.OpenGapAt.Should().BeNull();
        follower.OptOk.Should().BeTrue();
        follower.Complete.Should().BeFalse();
    }

    [Fact]
    public void An_open_starting_a_chain_this_replica_never_saw_reports_no_gap()
    {
        var follower = Follower();

        var result = follower.Apply(Open(A, 10), NothingProducedHere);

        result.Gap.Should().BeNull();
        result.Deliver.Should().BeNull();
        follower.CurrentSession.Should().Be(A);
        follower.LastQ.Should().Be(0);
        follower.OptOk.Should().BeTrue();
        follower.Position.Should().Be(new StreamId(10, 0));
    }

    [Fact]
    public void An_open_that_does_not_continue_from_the_session_last_seen_reports_a_broken_chain()
    {
        var follower = Following(A, 2);

        var result = follower.Apply(Open(B, 20, prior: C, priorLastQ: 2), NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.ChainBroken);
        follower.CurrentSession.Should().Be(B);
        follower.LastQ.Should().Be(0);
    }

    [Fact]
    public void An_open_whose_predecessor_assigned_more_than_this_replica_saw_reports_a_trimmed_past()
    {
        var follower = Following(A, 2);

        var result = follower.Apply(Open(B, 20, prior: A, priorLastQ: 9), NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.TrimmedPast);
    }

    [Fact]
    public void An_open_over_a_predecessor_that_did_not_close_cleanly_reports_an_unclean_end()
    {
        var follower = Following(A, 2);

        var result = follower.Apply(Open(B, 20, prior: A, priorLastQ: 2, priorClosed: false), NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.SessionEndedUnclean);
    }

    [Fact]
    public void A_clean_handover_between_sessions_reports_no_gap()
    {
        var follower = Following(A, 2);
        follower.Apply(Close(A, 19, 2), NothingProducedHere);

        var result = follower.Apply(Open(B, 20, prior: A, priorLastQ: 2), NothingProducedHere);

        result.Gap.Should().BeNull();
        follower.OpenGapAt.Should().BeNull();
        follower.CurrentSession.Should().Be(B);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("a-different-plugin-version")]
    public void An_open_this_replica_cannot_consume_clears_opt_ok_and_reports_the_owner_not_replicating(string opt)
    {
        var follower = Following(A, 2);
        follower.Apply(Close(A, 19, 2), NothingProducedHere);

        var result = follower.Apply(Open(B, 20, prior: A, priorLastQ: 2, opt: opt), NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.NotReplicated);
        follower.OpenGapReason.Should().Be(ObservationGapReason.NotReplicated);
        follower.OptOk.Should().BeFalse();
        follower.OpenGapAt.Should().Be(new StreamId(20, 0));
        follower.Complete.Should().BeFalse();
    }

    [Fact]
    public void An_open_that_both_breaks_the_chain_and_opts_out_reports_the_broken_chain()
    {
        var follower = Following(A, 2);

        var result = follower.Apply(Open(B, 20, prior: C, priorLastQ: 2, opt: "off"), NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.ChainBroken);
        follower.OptOk.Should().BeFalse();
    }

    [Fact]
    public void An_open_with_no_readable_marker_reports_a_broken_chain()
    {
        var follower = Following(A, 2);
        var unreadable = new ObservationStreamEntry(new StreamId(20, 0), ObservationEntryKind.Open, B, 0, string.Empty,
            string.Empty, 0, ObservationDrop.None, null, null);

        var result = follower.Apply(unreadable, NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.ChainBroken);
    }

    [Fact]
    public void The_gap_an_opt_mismatch_opened_survives_two_matching_opens()
    {
        var follower = Following(A, 2);
        follower.Apply(Close(A, 19, 2), NothingProducedHere);
        follower.Apply(Open(B, 20, prior: A, priorLastQ: 2, opt: "off"), NothingProducedHere);
        follower.Apply(Close(B, 29, 0), NothingProducedHere);

        var second = follower.Apply(Open(C, 30, prior: B, priorLastQ: 0), NothingProducedHere);
        follower.Apply(Close(C, 39, 0), NothingProducedHere);
        var third = follower.Apply(Open(A, 40, prior: C, priorLastQ: 0), NothingProducedHere);

        second.Gap.Should().BeNull();
        third.Gap.Should().BeNull();
        follower.OptOk.Should().BeTrue();
        follower.OpenGapAt.Should().Be(new StreamId(20, 0));
        follower.OpenGapReason.Should().Be(ObservationGapReason.NotReplicated);
        follower.Complete.Should().BeFalse();
    }

    [Fact]
    public void A_close_naming_a_q_this_replica_never_saw_reports_a_sequence_jump()
    {
        var follower = Following(A, 2);

        var result = follower.Apply(Close(A, 19, 5), NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.SequenceJump);
        result.Deliver.Should().BeNull();
        follower.Position.Should().Be(new StreamId(19, 0));
    }

    [Fact]
    public void A_close_at_or_below_the_last_q_seen_reports_nothing_and_is_not_delivered()
    {
        var follower = Following(A, 2);

        var result = follower.Apply(Close(A, 19, 2), NothingProducedHere);

        result.Gap.Should().BeNull();
        result.Deliver.Should().BeNull();
        follower.Complete.Should().BeFalse();
        follower.OpenGapAt.Should().BeNull();
    }

    [Fact]
    public void A_close_of_another_session_reports_a_broken_chain()
    {
        var follower = Following(A, 2);

        var result = follower.Apply(Close(B, 19, 0), NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.ChainBroken);
    }

    [Fact]
    public void Entries_in_sequence_are_delivered_as_they_are()
    {
        var follower = Follower();
        follower.Apply(Open(A, 1), NothingProducedHere);
        var entry = Data(A, 1, 2);

        var result = follower.Apply(entry, NothingProducedHere);

        result.Deliver.Should().BeSameAs(entry);
        result.Gap.Should().BeNull();
        follower.LastQ.Should().Be(1);
    }

    [Fact]
    public void A_sequence_number_already_applied_is_skipped_without_a_gap()
    {
        var follower = Following(A, 3);

        var result = follower.Apply(Data(A, 2, 90), NothingProducedHere);

        result.Deliver.Should().BeNull();
        result.Gap.Should().BeNull();
        follower.LastQ.Should().Be(3);
        follower.Position.Should().Be(new StreamId(90, 0));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    public void A_skipped_sequence_number_with_no_marker_reports_a_sequence_jump_and_still_delivers(long q)
    {
        var follower = Following(A, 1);
        var entry = Data(A, q, 90);

        var result = follower.Apply(entry, NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.SequenceJump);
        result.Deliver.Should().BeSameAs(entry);
        follower.LastQ.Should().Be(q);
    }

    [Fact]
    public void The_next_sequence_number_after_the_last_one_seen_reports_no_gap()
    {
        var follower = Following(A, 3);

        var result = follower.Apply(Data(A, 4, 90), NothingProducedHere);

        result.Gap.Should().BeNull();
        follower.Complete.Should().BeFalse();
        follower.OpenGapAt.Should().BeNull();
    }

    [Theory]
    [InlineData(ObservationDrop.TooLarge, ObservationGapReason.EntryTooLarge)]
    [InlineData(ObservationDrop.Overflow, ObservationGapReason.WriterOverflow)]
    [InlineData(ObservationDrop.Paused, ObservationGapReason.WriterPaused)]
    public void A_drop_marker_reports_its_own_reason_and_is_never_delivered(ObservationDrop drop, ObservationGapReason reason)
    {
        var follower = Following(A, 1);

        var result = follower.Apply(Data(A, 2, 90, drop), NothingProducedHere);

        result.Gap.Should().Be(reason);
        result.Deliver.Should().BeNull();
        follower.LastQ.Should().Be(2);
    }

    [Theory]
    [InlineData(ObservationDrop.TooLarge, ObservationGapReason.EntryTooLarge)]
    [InlineData(ObservationDrop.Overflow, ObservationGapReason.WriterOverflow)]
    [InlineData(ObservationDrop.Paused, ObservationGapReason.WriterPaused)]
    public void A_collapsed_run_of_drops_reports_the_reason_once_at_its_last_q_and_then_resyncs(ObservationDrop drop,
        ObservationGapReason reason)
    {
        var follower = Following(A, 1);
        var next = Data(A, 6, 91);

        var run = follower.Apply(Data(A, 5, 90, drop), NothingProducedHere);
        var after = follower.Apply(next, NothingProducedHere);

        run.Gap.Should().Be(reason);
        run.Deliver.Should().BeNull();
        after.Gap.Should().BeNull();
        after.Deliver.Should().BeSameAs(next);
        follower.LastQ.Should().Be(6);
    }

    [Fact]
    public void An_undecodable_entry_reports_a_gap_and_moves_neither_session_nor_sequence()
    {
        var follower = Following(A, 1);

        var result = follower.Apply(Unreadable(90), NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.ChainBroken);
        result.Deliver.Should().BeNull();
        follower.CurrentSession.Should().Be(A, "a session this host cannot read says nothing about the chain");
        follower.LastQ.Should().Be(1);
        follower.Position.Should().Be(new StreamId(90, 0));
    }

    [Fact]
    public void A_run_of_undecodable_entries_reports_each_one_and_the_chain_resyncs_after_it()
    {
        var follower = Following(A, 1);
        var next = Data(A, 2, 93);

        var run = new[] { follower.Apply(Unreadable(90), NothingProducedHere), follower.Apply(Unreadable(91), NothingProducedHere) };
        var after = follower.Apply(next, NothingProducedHere);

        run.Should().NotBeEmpty().And.OnlyContain(r => r.Gap == ObservationGapReason.ChainBroken);
        after.Gap.Should().BeNull();
        after.Deliver.Should().BeSameAs(next);
        follower.OpenGapAt.Should().Be(new StreamId(90, 0), "the first hole is the one a checkpoint must reach");
    }

    [Fact]
    public void A_data_entry_of_another_session_reports_a_broken_chain_and_resyncs_on_it()
    {
        var follower = Following(A, 3);
        var entry = Data(B, 7, 90);

        var result = follower.Apply(entry, NothingProducedHere);
        var next = follower.Apply(Data(B, 8, 91), NothingProducedHere);

        result.Gap.Should().Be(ObservationGapReason.ChainBroken);
        result.Deliver.Should().BeSameAs(entry);
        next.Gap.Should().BeNull();
        follower.CurrentSession.Should().Be(B);
        follower.LastQ.Should().Be(8);
    }

    [Fact]
    public void An_entry_this_process_produced_is_not_delivered_but_still_advances_the_sequence()
    {
        var follower = Following(A, 1);

        var result = follower.Apply(Data(A, 2, 90), (session, _) => session == A);

        result.Deliver.Should().BeNull();
        result.Gap.Should().BeNull();
        follower.LastQ.Should().Be(2);
    }

    [Fact]
    public void An_entry_another_process_produced_is_delivered_although_some_session_was_produced_here()
    {
        var follower = Following(A, 1);
        var entry = Data(A, 2, 90);

        var result = follower.Apply(entry, (session, _) => session == B);

        result.Deliver.Should().BeSameAs(entry);
    }

    [Fact]
    public void The_first_gap_is_the_one_recorded_and_later_gaps_do_not_move_it()
    {
        var follower = Following(A, 1);

        follower.Apply(Data(A, 5, 90), NothingProducedHere);
        follower.Apply(Data(A, 9, 91), NothingProducedHere);

        follower.OpenGapAt.Should().Be(new StreamId(90, 0));
        follower.OpenGapReason.Should().Be(ObservationGapReason.SequenceJump);
        follower.Complete.Should().BeFalse();
    }

    [Fact]
    public void A_gap_the_caller_opens_is_recorded_with_its_reason_and_position()
    {
        var follower = Following(A, 1);
        follower.Restore(Checkpoint(A, 1, 2));

        follower.OpenGap(ObservationGapReason.ColdStart, new StreamId(50, 0));

        follower.OpenGapAt.Should().Be(new StreamId(50, 0));
        follower.OpenGapReason.Should().Be(ObservationGapReason.ColdStart);
        follower.Complete.Should().BeFalse();
    }

    [Fact]
    public void A_gap_the_caller_opens_over_an_open_one_leaves_the_older_one_standing()
    {
        var follower = Following(A, 1);
        follower.Apply(Data(A, 5, 90), NothingProducedHere);

        follower.OpenGap(ObservationGapReason.RedisRestarted, new StreamId(95, 0));

        follower.OpenGapAt.Should().Be(new StreamId(90, 0));
        follower.OpenGapReason.Should().Be(ObservationGapReason.SequenceJump);
    }

    [Fact]
    public void A_restore_takes_the_checkpoints_position_session_sequence_and_completeness()
    {
        var follower = Following(A, 3);

        follower.Restore(Checkpoint(B, 4, 77));

        follower.Position.Should().Be(new StreamId(77, 0));
        follower.CurrentSession.Should().Be(B);
        follower.LastQ.Should().Be(4);
        follower.Complete.Should().BeTrue();
        follower.OpenGapAt.Should().BeNull();
        follower.OpenGapReason.Should().BeNull();
    }

    [Fact]
    public void A_restore_from_an_incomplete_checkpoint_stays_incomplete()
    {
        var follower = Following(A, 3);

        follower.Restore(Checkpoint(A, 3, 77, complete: false));

        follower.Complete.Should().BeFalse();
        follower.OpenGapAt.Should().BeNull();
    }

    [Fact]
    public void A_restore_leaves_the_opt_the_last_open_marker_decided()
    {
        var follower = Following(A, 1);
        follower.Apply(Open(B, 20, prior: A, priorLastQ: 1, opt: "off"), NothingProducedHere);

        follower.Restore(Checkpoint(B, 0, 20));

        follower.OptOk.Should().BeFalse();
    }

    [Fact]
    public void A_gap_found_while_replaying_after_a_checkpoint_takes_completeness_away_again()
    {
        var follower = Following(A, 1);
        follower.Apply(Data(A, 5, 90), NothingProducedHere);
        follower.Restore(Checkpoint(A, 5, 90));

        follower.Apply(Data(A, 8, 91), NothingProducedHere);

        follower.Complete.Should().BeFalse();
        follower.OpenGapAt.Should().Be(new StreamId(91, 0));
    }

    [Fact]
    public void A_restore_short_of_the_open_gap_leaves_it_standing_and_vouches_for_nothing()
    {
        var follower = Following(A, 1);
        follower.Apply(Data(A, 5, 90), NothingProducedHere);

        follower.Restore(Checkpoint(A, 1, 80));

        follower.Position.Should().Be(new StreamId(80, 0));
        follower.LastQ.Should().Be(1);
        follower.OpenGapAt.Should().Be(new StreamId(90, 0), "the entries between the checkpoint and the gap are still lost");
        follower.OpenGapReason.Should().Be(ObservationGapReason.SequenceJump);
        follower.Complete.Should().BeFalse();
    }

    [Fact]
    public void A_restore_that_reaches_the_open_gap_closes_it()
    {
        var follower = Following(A, 1);
        follower.Apply(Data(A, 5, 90), NothingProducedHere);

        follower.Restore(Checkpoint(A, 5, 90));

        follower.OpenGapAt.Should().BeNull();
        follower.Complete.Should().BeTrue();
    }

    [Fact]
    public void An_entry_at_or_below_the_position_does_not_move_it_backwards()
    {
        var follower = Following(A, 3);

        follower.Apply(Data(A, 4, 2), NothingProducedHere);

        follower.Position.Should().Be(new StreamId(4, 0), "the chain stands where the furthest entry read left it");
    }

    [Fact]
    public void Nothing_is_delivered_while_the_owner_replicates_an_opt_this_replica_cannot_apply()
    {
        var follower = Following(A, 2);
        follower.Apply(Close(A, 19, 2), NothingProducedHere);
        follower.Apply(Open(B, 20, prior: A, priorLastQ: 2, opt: "a-different-plugin-version"), NothingProducedHere);

        var result = follower.Apply(Data(B, 1, 21), NothingProducedHere);

        result.Deliver.Should().BeNull();
        result.Gap.Should().BeNull("the chain itself is whole; it is the opt that withholds");
        follower.LastQ.Should().Be(1, "the chain is followed regardless");
        follower.OptOk.Should().BeFalse();
    }

    [Fact]
    public void A_matching_open_after_an_opt_mismatch_delivers_again()
    {
        var follower = Following(A, 2);
        follower.Apply(Open(B, 20, prior: A, priorLastQ: 2, opt: "off"), NothingProducedHere);
        follower.Apply(Close(B, 29, 0), NothingProducedHere);
        follower.Apply(Open(C, 30, prior: B, priorLastQ: 0), NothingProducedHere);
        var entry = Data(C, 1, 31);

        follower.Apply(entry, NothingProducedHere).Deliver.Should().BeSameAs(entry);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("a-different-plugin-version")]
    [InlineData("")]
    [InlineData(null)]
    public void An_owners_cursor_naming_an_opt_this_replica_cannot_apply_withholds_and_reports_it(string? ownerOpt)
    {
        var follower = Follower();
        follower.Restore(Checkpoint(A, 3, 80));

        follower.SetOpt(ownerOpt);
        var result = follower.Apply(Data(A, 4, 81), NothingProducedHere);

        follower.OptOk.Should().BeFalse();
        follower.OpenGapReason.Should().Be(ObservationGapReason.NotReplicated);
        follower.OpenGapAt.Should().Be(new StreamId(80, 0), "the hole starts where the restore left the chain");
        follower.Complete.Should().BeFalse();
        result.Deliver.Should().BeNull();
    }

    [Fact]
    public void An_owners_cursor_naming_this_replicas_own_opt_delivers_after_a_restore()
    {
        var follower = Follower();
        follower.Restore(Checkpoint(A, 3, 80));
        var entry = Data(A, 4, 81);

        follower.SetOpt(LocalOpt);

        follower.OptOk.Should().BeTrue();
        follower.Apply(entry, NothingProducedHere).Deliver.Should().BeSameAs(entry);
        follower.OpenGapAt.Should().BeNull();
    }

    [Fact]
    public void An_owners_cursor_never_overrides_the_opt_an_open_marker_settled()
    {
        var follower = Follower();
        follower.Apply(Open(A, 10, opt: "a-different-plugin-version"), NothingProducedHere);

        follower.SetOpt(LocalOpt);

        follower.OptOk.Should().BeFalse();
        follower.Apply(Data(A, 1, 11), NothingProducedHere).Deliver.Should().BeNull();
    }

    [Fact]
    public void A_restore_lets_the_owners_cursor_decide_the_opt_again()
    {
        var follower = Follower();
        follower.Apply(Open(A, 10, opt: "a-different-plugin-version"), NothingProducedHere);

        follower.Restore(Checkpoint(A, 0, 10));
        follower.SetOpt(LocalOpt);

        follower.OptOk.Should().BeTrue();
    }

    [Fact]
    public void A_rewind_never_passes_the_start_of_the_session_it_stands_in()
    {
        var follower = Following(A, 2);

        follower.Rewind(StreamId.Zero);

        follower.Position.Should().Be(new StreamId(1, 0), "the session's own open marker is where its history starts");
        follower.CurrentSession.Should().Be(A);
        follower.LastQ.Should().Be(2);
    }

    [Fact]
    public void Entries_re_read_after_a_rewind_are_not_delivered_again()
    {
        var follower = Following(A, 0);
        var first = Data(A, 1, 10);
        var second = Data(A, 2, 11);
        follower.Apply(first, NothingProducedHere).Deliver.Should().BeSameAs(first);
        follower.Apply(second, NothingProducedHere).Deliver.Should().BeSameAs(second);

        follower.Rewind(new StreamId(9, 0));

        follower.Apply(first, NothingProducedHere).Deliver.Should().BeNull();
        follower.Apply(second, NothingProducedHere).Deliver.Should().BeNull();
        follower.LastQ.Should().Be(2);
    }

    [Fact]
    public void A_rewind_after_a_restore_never_passes_the_checkpoint_it_resumed_from()
    {
        var follower = Following(A, 2);
        follower.Restore(Checkpoint(B, 4, 80));

        follower.Rewind(new StreamId(2, 0));

        follower.Position.Should().Be(new StreamId(80, 0));
        follower.CurrentSession.Should().Be(B);
        follower.LastQ.Should().Be(4);
    }

    [Fact]
    public void Across_a_generated_chain_the_sequence_never_goes_backwards_and_nothing_is_delivered_twice()
    {
        var random = new Random(20260917);
        var follower = Follower();
        var delivered = new HashSet<(Guid, long)>();
        var producedHere = new HashSet<Guid>();
        var applied = new List<ObservationStreamEntry>();
        var deliveries = 0;
        var position = StreamId.Zero;
        var session = Guid.Empty;
        long q = 0;
        long id = 0;

        ObservationApplyResult Use(ObservationStreamEntry entry)
        {
            applied.Add(entry);
            return follower.Apply(entry, (session, _) => producedHere.Contains(session));
        }

        for (var step = 0; step < 4000; step++)
        {
            id++;
            var seenSession = follower.CurrentSession;
            var seenQ = follower.LastQ;
            ObservationApplyResult result;
            switch (random.Next(12))
            {
                case 0:
                    var next = Guid.NewGuid();
                    if (random.Next(8) == 0) producedHere.Add(next);
                    result = Use(Open(next, id, prior: random.Next(4) == 0 ? Guid.NewGuid() : session, priorLastQ: q,
                        priorClosed: random.Next(4) != 0, opt: random.Next(5) == 0 ? "off" : LocalOpt));
                    (session, q) = (next, 0);
                    break;
                case 1:
                    result = Use(Close(session, id, q + random.Next(3)));
                    break;
                case 2:
                    result = Use(Data(session, Math.Max(1, q - random.Next(3)), id));
                    break;
                case 3:
                    q += 1 + random.Next(3);
                    result = Use(Data(session, q, id, ObservationDrop.Overflow));
                    break;
                case 10:
                    follower.Rewind(new StreamId(Math.Max(1, id - random.Next(20)), 0));
                    follower.Position.Should().BeGreaterThanOrEqualTo(follower.SessionStartId);
                    foreach (var again in applied.Where(entry => entry.Id > follower.Position).ToList())
                        if (follower.Apply(again, (session, _) => producedHere.Contains(session)).Deliver is { } twice)
                            delivered.Add((twice.Session, twice.Q)).Should()
                                .BeTrue("what the chain already applied is not handed on again");
                    follower.LastQ.Should().BeGreaterThanOrEqualTo(seenQ, "a re-read never takes the sequence back");
                    (session, q, position) = (follower.CurrentSession, follower.LastQ, follower.Position);
                    continue;
                case 11:
                    var gapAt = follower.OpenGapAt;
                    var resume = Math.Max(1, id - random.Next(5));
                    var resumeQ = Math.Max(0, q - random.Next(3));
                    follower.Restore(Checkpoint(session, resumeQ, resume));
                    follower.Position.Should().Be(new StreamId(resume, 0));
                    follower.CurrentSession.Should().Be(session);
                    follower.LastQ.Should().Be(resumeQ);
                    if (gapAt is { } at && new StreamId(resume, 0) < at)
                    {
                        follower.OpenGapAt.Should().Be(at, "a checkpoint short of the gap leaves it open");
                        follower.Complete.Should().BeFalse();
                    }
                    else
                    {
                        follower.OpenGapAt.Should().BeNull();
                        follower.Complete.Should().BeTrue();
                    }

                    (q, position) = (resumeQ, follower.Position);
                    delivered.RemoveWhere(seen => seen.Item2 > resumeQ);
                    applied.RemoveAll(entry => entry.Id <= follower.Position);
                    continue;
                default:
                    q += random.Next(4) == 0 ? 1 + random.Next(5) : 1;
                    result = Use(Data(session, q, id));
                    break;
            }

            follower.Position.Should().Be(new StreamId(id, 0));
            follower.Position.Should().BeGreaterThan(position);
            position = follower.Position;
            if (follower.CurrentSession == seenSession) follower.LastQ.Should().BeGreaterThanOrEqualTo(seenQ);
            if (result.Gap is not null) follower.Complete.Should().BeFalse();
            if (result.Deliver is { } entry)
            {
                follower.OptOk.Should().BeTrue("nothing is handed on under an opt this replica cannot apply");
                producedHere.Should().NotContain(entry.Session);
                entry.Drop.Should().Be(ObservationDrop.None);
                delivered.Add((entry.Session, entry.Q)).Should().BeTrue();
                deliveries++;
            }
        }

        deliveries.Should().BePositive();
    }
}
