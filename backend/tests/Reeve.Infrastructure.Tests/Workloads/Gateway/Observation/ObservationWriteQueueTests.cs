using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationWriteQueueTests
{
    private const string Kind = "k";
    private const string Id = "m";
    private const long Large = long.MaxValue / 4;

    private static long DataCost(int payloadBytes) => ObservationWriteQueue.DataCost(Kind, Id, payloadBytes);
    private static long MarkerCost => ObservationWriteQueue.MarkerCost(Kind, Id);

    private static ObservationWriteQueue Queue(long capacity, long processCapacity = Large) =>
        new(capacity, new ObservationProcessBudget(processCapacity));

    private static long Assign(ObservationWriteQueue queue, int payloadBytes = 10)
    {
        var q = AssignHeld(queue, payloadBytes);
        queue.Complete(q);
        return q;
    }

    private static long AssignHeld(ObservationWriteQueue queue, int payloadBytes = 10) =>
        queue.Assign(Kind, Id, 1234, new byte[payloadBytes]);

    private static void AckAll(ObservationWriteQueue queue, long idBase = 1000)
    {
        var taken = queue.Peek(int.MaxValue, Large);
        queue.Acknowledge(taken, taken.Select(e => (e.Q, new StreamId(idBase + e.Q, 0))).ToList());
    }

    [Fact]
    public void Sequence_numbers_are_contiguous_including_drops()
    {
        var queue = Queue(capacity: DataCost(10) + MarkerCost);

        var qs = Enumerable.Range(0, 5).Select(_ => Assign(queue)).ToList();

        qs.Should().Equal(1, 2, 3, 4, 5);
        queue.AssignedQ.Should().Be(5);
        queue.Peek(int.MaxValue, Large).Select(e => (e.Q, e.Drop)).Should().Equal((1, ObservationDrop.None),
            (5, ObservationDrop.Overflow));
    }

    [Fact]
    public void An_assigned_observation_is_not_publishable_until_its_dispatch_returned()
    {
        var queue = Queue(Large);

        var q = AssignHeld(queue);

        queue.AssignedQ.Should().Be(q);
        queue.Count.Should().Be(0, "the pump may not publish a frame the plugin has not seen");
        queue.Peek(10, Large).Should().BeEmpty();
        queue.QueuedBytes.Should().Be(DataCost(10), "it is held in memory, not discarded");
    }

    [Fact]
    public void Completing_a_dispatch_makes_its_observation_publishable()
    {
        var queue = Queue(Large);
        var q = AssignHeld(queue);

        queue.Complete(q);

        queue.Count.Should().Be(1);
        queue.Peek(10, Large).Select(e => e.Q).Should().Equal(q);
    }

    [Fact]
    public void Observations_are_released_in_q_order_and_never_past_what_is_resolved()
    {
        var queue = Queue(Large);
        var first = AssignHeld(queue);
        var second = AssignHeld(queue);
        var third = AssignHeld(queue);

        queue.Complete(second);

        queue.Peek(10, Large).Select(e => e.Q).Should().Equal(first, second);
        queue.Complete(third);
        queue.Peek(10, Large).Select(e => e.Q).Should().Equal(first, second, third);
    }

    [Fact]
    public void A_batch_that_preceded_a_held_observation_never_acknowledges_it_away()
    {
        var queue = Queue(Large);
        var first = Assign(queue);
        var held = AssignHeld(queue);

        AckAll(queue);

        queue.Count.Should().Be(0);
        queue.Complete(held);
        queue.Peek(10, Large).Select(e => e.Q).Should().Equal(held);
        first.Should().Be(1);
    }

    [Fact]
    public void A_dropped_dispatch_still_publishes_the_frames_it_lost()
    {
        var queue = Queue(Large);
        var first = AssignHeld(queue);
        var second = AssignHeld(queue);

        queue.Dropped(first);

        queue.Peek(10, Large).Select(e => (e.Q, e.Drop)).Should()
            .Equal((first, ObservationDrop.None), (second, ObservationDrop.None));
    }

    [Fact]
    public void A_dropped_dispatch_caps_the_checkpoint_below_what_it_lost()
    {
        var queue = Queue(Large);
        var first = Assign(queue);
        AckAll(queue);
        var lost = AssignHeld(queue);

        queue.Dropped(lost);
        queue.Complete(lost);
        AckAll(queue);

        queue.CheckpointPosition().Q.Should().Be(first);
    }

    [Fact]
    public void Releasing_everything_at_close_publishes_what_was_left_unresolved_and_records_it_as_a_hole()
    {
        var queue = Queue(Large);
        var applied = Assign(queue);
        var unresolved = AssignHeld(queue);

        queue.ReleaseAll();

        queue.Peek(10, Large).Select(e => e.Q).Should().Equal(applied, unresolved);
        queue.CheckpointPosition().Q.Should().Be(applied);
        unresolved.Should().Be(applied + 1);
    }

    [Fact]
    public void A_dispatch_that_returns_after_the_close_never_lifts_the_checkpoint()
    {
        var queue = Queue(Large);
        var applied = Assign(queue);
        var unresolved = AssignHeld(queue);
        queue.ReleaseAll();

        queue.Complete(unresolved);

        queue.CheckpointPosition().Q.Should().Be(applied,
            "what a close released never reached the plugin, whatever returns afterwards");
    }

    [Fact]
    public void A_held_observation_asks_for_its_room_only_when_it_is_released()
    {
        var process = new ObservationProcessBudget(Large);
        var queue = new ObservationWriteQueue(Large, process);
        var held = AssignHeld(queue, payloadBytes: 1000);

        process.UsedBytes.Should().Be(0, "a frame nobody has ruled on is not publishable, so it competes for no room");
        queue.QueuedBytes.Should().Be(DataCost(1000), "though its bytes are in memory and counted as such");

        queue.Complete(held);

        process.UsedBytes.Should().Be(DataCost(1000), "the room is taken where the frame first needs it");

        queue.Dispose();

        process.UsedBytes.Should().Be(0, "a session that ends keeps nothing of the process budget");
        queue.QueuedBytes.Should().Be(0);
    }

    [Fact]
    public void Releasing_everything_when_nothing_is_held_records_no_hole()
    {
        var queue = Queue(Large);
        var applied = Assign(queue);

        queue.ReleaseAll();

        queue.CheckpointPosition().Q.Should().Be(applied);
    }

    [Fact]
    public void A_frame_whose_dispatch_resolved_after_a_pause_is_published_as_a_marker()
    {
        var queue = Queue(Large);
        var held = AssignHeld(queue);

        queue.Pause(ObservationDrop.Paused);
        queue.Complete(held);

        var entry = queue.Peek(10, Large).Should().ContainSingle().Subject;
        entry.Q.Should().Be(held);
        entry.Drop.Should().Be(ObservationDrop.Paused);
        entry.Payload.Should().BeNull();
        queue.QueuedBytes.Should().Be(MarkerCost);
    }

    [Fact]
    public void A_frame_held_across_a_pause_and_a_resume_is_published_whole()
    {
        var queue = Queue(Large);
        var held = AssignHeld(queue);

        queue.Pause(ObservationDrop.Paused);
        queue.Resume();
        queue.Complete(held);

        var entry = queue.Peek(10, Large).Should().ContainSingle().Subject;
        entry.Drop.Should().Be(ObservationDrop.None);
        entry.Payload.Should().NotBeNull();
    }

    [Fact]
    public void A_pending_wait_completes_when_a_dispatch_resolves()
    {
        var queue = Queue(Large);
        var held = AssignHeld(queue);
        var waiting = queue.WhenReady(entries: 1, bytes: 1);

        waiting.IsCompleted.Should().BeFalse("nothing is publishable while the plugin still has the frame");
        queue.Complete(held);

        waiting.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void A_pending_wait_completes_when_a_dispatch_is_dropped()
    {
        var queue = Queue(Large);
        AssignHeld(queue);
        var waiting = queue.WhenReady(entries: 1, bytes: 1);

        queue.Dropped(1);

        waiting.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void Held_bytes_do_not_make_the_queue_ready()
    {
        var queue = Queue(Large);
        AssignHeld(queue, payloadBytes: 4096);

        queue.WhenReady(entries: int.MaxValue, bytes: 1).IsCompleted.Should().BeFalse();
    }

    [Fact]
    public void An_observation_is_queued_verbatim()
    {
        var queue = Queue(Large);
        var payload = "{\"a\":1}"u8.ToArray();

        queue.Assign("state", "msg-7", 42, payload).Should().Be(1);
        queue.Complete(1);

        var entry = queue.Peek(10, Large).Should().ContainSingle().Subject;
        entry.Should().BeEquivalentTo(new ObservationEntry(1, "state", "msg-7", 42, ObservationDrop.None, payload));
        queue.Count.Should().Be(1);
        queue.QueuedBytes.Should().Be(ObservationWriteQueue.DataCost("state", "msg-7", payload.Length));
    }

    [Fact]
    public void Session_overflow_queues_an_overflow_marker_and_still_consumes_q()
    {
        var queue = Queue(capacity: DataCost(10));

        Assign(queue).Should().Be(1);
        Assign(queue).Should().Be(2);

        var entries = queue.Peek(10, Large);
        entries.Select(e => (e.Q, e.Drop)).Should().Equal((1, ObservationDrop.None), (2, ObservationDrop.Overflow));
        entries[1].Payload.Should().BeNull();
        entries[1].Kind.Should().Be(Kind);
        entries[1].MessageId.Should().Be(Id);
        Assign(queue).Should().Be(3);
    }

    [Fact]
    public void Consecutive_drops_of_one_reason_share_one_marker_carrying_the_latest_q_and_message()
    {
        var queue = Queue(capacity: 0);

        queue.Assign("a", "m1", 11, new byte[10]).Should().Be(1);
        queue.Assign("b", "m2-longer", 22, new byte[10]).Should().Be(2);
        queue.Assign("c", "m3", 33, new byte[10]).Should().Be(3);
        queue.Complete(3);

        queue.Peek(10, Large).Should().ContainSingle().Which.Should()
            .BeEquivalentTo(new ObservationEntry(3, "c", "m3", 33, ObservationDrop.Overflow, null));
        queue.Count.Should().Be(1);
        queue.QueuedBytes.Should().Be(ObservationWriteQueue.MarkerCost("c", "m3"));
    }

    [Fact]
    public void Drops_separated_by_data_or_of_another_reason_keep_their_own_markers()
    {
        var queue = Queue(capacity: DataCost(10));
        Assign(queue);
        Assign(queue);
        queue.Acknowledge(queue.Peek(1, Large), [(1, new StreamId(9, 0))]);
        Assign(queue);
        Assign(queue);

        queue.Peek(10, Large).Select(e => (e.Q, e.Drop)).Should().Equal((2, ObservationDrop.Overflow),
            (3, ObservationDrop.None), (4, ObservationDrop.Overflow));
        queue.Pause(ObservationDrop.Paused);
        Assign(queue);
        queue.Peek(10, Large).Select(e => (e.Q, e.Drop)).Should().Equal((2, ObservationDrop.Overflow),
            (3, ObservationDrop.Paused), (4, ObservationDrop.Overflow), (5, ObservationDrop.Paused));
    }

    [Fact]
    public void A_marker_already_taken_is_replaced_by_a_later_drop_and_survives_the_acknowledgement()
    {
        var queue = Queue(capacity: 0);
        Assign(queue);
        var taken = queue.Peek(10, Large);

        Assign(queue);
        queue.Acknowledge(taken, [(1, new StreamId(7, 0))]);

        taken.Should().ContainSingle().Which.Q.Should().Be(1, "what was taken does not change under the pump");
        queue.Peek(10, Large).Select(e => (e.Q, e.Drop)).Should().Equal((2, ObservationDrop.Overflow));
        queue.QueuedBytes.Should().Be(MarkerCost);
    }

    [Fact]
    public void A_collapsed_marker_whose_new_message_would_not_fit_keeps_its_message_and_takes_the_new_q()
    {
        var queue = Queue(capacity: 0);
        var reasons = new[] { ObservationDrop.Overflow, ObservationDrop.Paused };
        for (var i = 0; i < 6; i++) Drop(queue, reasons[i % 2], new string('y', ObservationWriteQueue.MarkerStringChars));
        Drop(queue, ObservationDrop.Overflow, new string('y', 200));
        Drop(queue, ObservationDrop.Paused, "first");
        var held = queue.QueuedBytes;

        Drop(queue, ObservationDrop.Paused, new string('x', ObservationWriteQueue.MarkerStringChars));

        queue.Peek(10, Large)[^1].Should().BeEquivalentTo(new ObservationEntry(9, Kind, "first", 1, ObservationDrop.Paused, null));
        queue.QueuedBytes.Should().Be(held);
    }

    [Fact]
    public void A_marker_keeps_a_bounded_prefix_of_its_kind_and_message_id_so_any_drop_is_marked()
    {
        var queue = Queue(capacity: 0);
        var kind = new string('k', 5_000);
        var surrogateAtTheCut = new string('a', ObservationWriteQueue.MarkerStringChars - 1) + "\U0001F600" + new string('b', 10_000);

        queue.Assign(kind, new string('m', 100_000), 1, new byte[10]).Should().Be(1);
        queue.Complete(1);
        queue.Pause(ObservationDrop.Paused);
        queue.Assign(Kind, surrogateAtTheCut, 2, new byte[10]).Should().Be(2);
        queue.Complete(2);

        var markers = queue.Peek(10, Large);
        markers.Select(m => (m.Q, m.Drop)).Should().Equal((1, ObservationDrop.Overflow), (2, ObservationDrop.Paused));
        markers[0].Kind.Should().Be(new string('k', ObservationWriteQueue.MarkerStringChars));
        markers[0].MessageId.Should().Be(new string('m', ObservationWriteQueue.MarkerStringChars));
        markers[1].MessageId.Should().Be(new string('a', ObservationWriteQueue.MarkerStringChars - 1), "a surrogate pair is never split");
        queue.QueuedBytes.Should().BeLessThanOrEqualTo(ObservationWriteQueue.MarkerAllowanceBytes);
    }

    [Fact]
    public void A_payload_is_materialised_for_every_observation_a_live_queue_takes_in()
    {
        var queue = Queue(capacity: DataCost(4));
        var materialised = 0;
        byte[] Materialise(int size)
        {
            materialised++;
            return new byte[size];
        }

        queue.Assign(Kind, Id, 1, 4, 4, Materialise).Should().Be(1);
        queue.Assign(Kind, Id, 2, 4, 4, Materialise).Should().Be(2);
        materialised.Should().Be(2,
            "what a held frame becomes is decided when it is released, so its bytes are taken while it may still be published");

        queue.Complete(2);
        queue.Peek(10, Large).Select(e => e.Drop).Should().Equal(ObservationDrop.None, ObservationDrop.Overflow);
        AckAll(queue);
        queue.Dispose();
        queue.Assign(Kind, Id, 4, 4, 4, Materialise).Should().Be(3);

        materialised.Should().Be(2, "a disposed queue copies no payload");
        queue.QueuedBytes.Should().Be(0);
    }

    private static void Drop(ObservationWriteQueue queue, ObservationDrop reason, string messageId)
    {
        if (reason == ObservationDrop.Paused) queue.Pause(reason);
        else queue.Resume();
        queue.Complete(queue.Assign(Kind, messageId, 1, new byte[10]));
    }

    [Fact]
    public void Markers_beyond_their_fixed_allowance_consume_q_with_nothing_queued()
    {
        var queue = Queue(capacity: 0);
        const int total = 10_000;

        for (var i = 0; i < total; i++)
        {
            if (i % 2 == 0) queue.Pause(ObservationDrop.Paused);
            else queue.Resume();
            Assign(queue);
        }

        queue.AssignedQ.Should().Be(total);
        queue.Count.Should().Be((int)(ObservationWriteQueue.MarkerAllowanceBytes / MarkerCost));
        queue.QueuedBytes.Should().BeLessThanOrEqualTo(ObservationWriteQueue.MarkerAllowanceBytes);
        queue.Peek(int.MaxValue, Large).Select(e => e.Q).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_long_message_id_counts_against_the_capacity()
    {
        var longId = new string('x', 1000);
        var queue = Queue(capacity: ObservationWriteQueue.MarkerCost(Kind, longId));

        queue.Assign(Kind, longId, 0, new byte[10]).Should().Be(1);
        queue.Complete(1);

        queue.Peek(10, Large).Should().ContainSingle().Which.Drop.Should().Be(ObservationDrop.Overflow);
    }

    [Fact]
    public void Process_budget_exhaustion_is_shared_across_queues()
    {
        var process = new ObservationProcessBudget(DataCost(10) * 3);
        var a = new ObservationWriteQueue(Large, process);
        var b = new ObservationWriteQueue(Large, process);

        Assign(a);
        Assign(b);
        Assign(a);
        Assign(b);

        a.Peek(10, Large).Select(e => e.Drop).Should().Equal(ObservationDrop.None, ObservationDrop.None);
        b.Peek(10, Large).Select(e => e.Drop).Should().Equal(ObservationDrop.None, ObservationDrop.Overflow);
        process.UsedBytes.Should().Be(DataCost(10) * 3);

        AckAll(a);
        process.UsedBytes.Should().Be(DataCost(10));
        Assign(b);
        b.Peek(10, Large).Select(e => e.Drop).Should().Equal(ObservationDrop.None, ObservationDrop.Overflow, ObservationDrop.None);
    }

    [Fact]
    public void Markers_never_draw_on_the_process_budget_and_a_long_run_of_drops_holds_one_marker()
    {
        var process = new ObservationProcessBudget(DataCost(10));
        var queue = new ObservationWriteQueue(Large, process);

        for (var i = 0; i < 100_000; i++) Assign(queue);

        process.UsedBytes.Should().Be(DataCost(10));
        queue.QueuedBytes.Should().Be(DataCost(10) + MarkerCost);
        queue.Peek(int.MaxValue, Large).Select(e => (e.Q, e.Drop)).Should().Equal((1, ObservationDrop.None),
            (100_000, ObservationDrop.Overflow));
    }

    [Fact]
    public void Many_paused_sessions_hold_at_most_the_marker_allowance_each()
    {
        var process = new ObservationProcessBudget(Large);
        var queues = Enumerable.Range(0, 100).Select(_ => new ObservationWriteQueue(Large, process)).ToList();

        foreach (var queue in queues)
        {
            for (var i = 0; i < 1000; i++) Assign(queue, payloadBytes: 1000);
            queue.Pause(ObservationDrop.Paused);
            for (var i = 0; i < 1000; i++) Assign(queue, payloadBytes: 1000);
        }

        process.UsedBytes.Should().Be(0);
        queues.Should().NotBeEmpty().And.OnlyContain(q => q.QueuedBytes <= ObservationWriteQueue.MarkerAllowanceBytes && q.Count == 1);
    }

    [Fact]
    public void Peek_respects_the_entry_limit()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 5; i++) Assign(queue);

        queue.Peek(3, Large).Select(e => e.Q).Should().Equal(1, 2, 3);
        queue.Count.Should().Be(5, "peeking takes nothing");
    }

    [Fact]
    public void Peek_respects_the_byte_limit()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 5; i++) Assign(queue);

        queue.Peek(10, 2 * DataCost(10)).Select(e => e.Q).Should().Equal(1, 2);
        queue.Peek(10, 3 * DataCost(10) - 1).Select(e => e.Q).Should().Equal(1, 2);
    }

    [Fact]
    public void Peek_returns_an_oversize_entry_alone()
    {
        var queue = Queue(Large);
        Assign(queue, payloadBytes: 5000);
        Assign(queue);

        queue.Peek(10, 100).Select(e => e.Q).Should().Equal(1);
        queue.Acknowledge(queue.Peek(1, Large), []);
        Assign(queue, payloadBytes: 5000);

        queue.Peek(10, DataCost(10) + 1).Select(e => e.Q).Should().Equal(2);
    }

    [Fact]
    public void Peek_on_an_empty_queue_returns_nothing()
    {
        Queue(Large).Peek(10, Large).Should().BeEmpty();
    }

    [Fact]
    public void Acknowledge_removes_exactly_the_taken_entries_and_frees_their_bytes()
    {
        var process = new ObservationProcessBudget(Large);
        var queue = new ObservationWriteQueue(Large, process);
        for (var i = 0; i < 3; i++) Assign(queue);

        var taken = queue.Peek(2, Large);
        Assign(queue);
        queue.Acknowledge(taken, [(1, new StreamId(5, 0)), (2, new StreamId(5, 1))]);

        queue.Peek(10, Large).Select(e => e.Q).Should().Equal(3, 4);
        queue.Count.Should().Be(2);
        queue.QueuedBytes.Should().Be(2 * DataCost(10));
        process.UsedBytes.Should().Be(2 * DataCost(10));
    }

    [Fact]
    public void Unacknowledged_entries_stay_for_a_retry()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 3; i++) Assign(queue);

        var first = queue.Peek(2, Large);
        var retry = queue.Peek(2, Large);

        retry.Should().BeEquivalentTo(first, o => o.WithStrictOrdering());
    }

    [Fact]
    public void Acknowledging_after_a_clear_leaves_later_assignments_alone()
    {
        var queue = Queue(Large);
        Assign(queue);
        var taken = queue.Peek(10, Large);

        queue.Clear();
        Assign(queue);
        queue.Acknowledge(taken, []);

        queue.Peek(10, Large).Select(e => e.Q).Should().Equal(2);
    }

    [Fact]
    public void Pausing_turns_queued_data_into_markers_and_frees_payload_bytes_in_q_order()
    {
        var process = new ObservationProcessBudget(Large);
        var queue = new ObservationWriteQueue(DataCost(10) * 2, process);
        Assign(queue);
        Assign(queue);
        Assign(queue);

        queue.Pause(ObservationDrop.Paused);

        queue.Peek(10, Large).Select(e => (e.Q, e.Drop, e.Payload)).Should().Equal(
            (2, ObservationDrop.Paused, (byte[]?)null),
            (3, ObservationDrop.Overflow, (byte[]?)null));
        process.UsedBytes.Should().Be(0);
        queue.QueuedBytes.Should().Be(2 * MarkerCost);
    }

    [Fact]
    public void Pausing_collapses_converted_data_but_keeps_markers_of_another_reason_between()
    {
        var process = new ObservationProcessBudget(Large);
        var queue = new ObservationWriteQueue(2 * DataCost(10), process);
        for (var i = 0; i < 3; i++) Assign(queue);
        queue.Acknowledge(queue.Peek(2, Large), [(1, new StreamId(9, 0)), (2, new StreamId(9, 1))]);
        for (var i = 0; i < 3; i++) Assign(queue);

        queue.Pause(ObservationDrop.Paused);

        queue.Peek(10, Large).Select(e => (e.Q, e.Drop)).Should().Equal((3, ObservationDrop.Overflow),
            (5, ObservationDrop.Paused), (6, ObservationDrop.Overflow));
        queue.QueuedBytes.Should().Be(3 * MarkerCost);
        process.UsedBytes.Should().Be(0);
    }

    [Fact]
    public void While_paused_new_assignments_queue_markers_until_resumed()
    {
        var process = new ObservationProcessBudget(Large);
        var queue = new ObservationWriteQueue(Large, process);
        queue.Pause(ObservationDrop.Paused);

        Assign(queue);
        process.UsedBytes.Should().Be(0);
        queue.Resume();
        Assign(queue);

        queue.Peek(10, Large).Select(e => e.Drop).Should().Equal(ObservationDrop.Paused, ObservationDrop.None);
    }

    [Fact]
    public void Acknowledging_entries_converted_after_they_were_taken_frees_their_marker_bytes()
    {
        var queue = Queue(Large);
        Assign(queue);
        var taken = queue.Peek(10, Large);

        queue.Pause(ObservationDrop.Paused);
        queue.Acknowledge(taken, []);

        queue.Count.Should().Be(0);
        queue.QueuedBytes.Should().Be(0);
    }

    [Fact]
    public void Clear_releases_everything_and_keeps_consuming_q()
    {
        var process = new ObservationProcessBudget(Large);
        var queue = new ObservationWriteQueue(DataCost(10), process);
        Assign(queue);
        Assign(queue);

        queue.Clear();

        queue.Count.Should().Be(0);
        queue.QueuedBytes.Should().Be(0);
        process.UsedBytes.Should().Be(0);
        Assign(queue).Should().Be(3);
        queue.Peek(10, Large).Should().ContainSingle().Which.Drop.Should().Be(ObservationDrop.None);
    }

    [Fact]
    public void A_disposed_queue_holds_no_bytes_and_queues_nothing_more()
    {
        var process = new ObservationProcessBudget(Large);
        var queue = new ObservationWriteQueue(Large, process);
        Assign(queue);

        queue.Dispose();
        Assign(queue).Should().Be(2);

        queue.Count.Should().Be(0);
        process.UsedBytes.Should().Be(0);
        queue.AssignedQ.Should().Be(2);
    }

    [Fact]
    public void Completed_q_is_a_monotonic_max_never_above_assigned()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 3; i++) AssignHeld(queue);

        queue.Complete(2);
        queue.Complete(1);
        queue.CompletedQ.Should().Be(2);

        queue.Complete(9);
        queue.CompletedQ.Should().Be(3);
    }

    [Fact]
    public void A_checkpoint_position_before_anything_was_appended_has_no_resume_id()
    {
        var queue = Queue(Large);
        queue.CheckpointPosition().Should().Be((0L, (StreamId?)null));
        Assign(queue);
        queue.Complete(1);

        queue.CheckpointPosition().Should().Be((1L, (StreamId?)null));
    }

    [Fact]
    public void With_completed_above_the_last_appended_q_the_resume_id_is_the_last_appended_id()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 3; i++) AssignHeld(queue);
        queue.Complete(2);
        var taken = queue.Peek(2, Large);
        queue.Acknowledge(taken, [(1, new StreamId(10, 0)), (2, new StreamId(10, 1))]);

        queue.Complete(3);

        queue.CheckpointPosition().Should().Be((3L, (StreamId?)new StreamId(10, 1)));
    }

    [Fact]
    public void A_sequence_number_that_never_reached_the_plugin_caps_every_checkpoint_after_it()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 4; i++) AssignHeld(queue);
        queue.Complete(2);
        AckAll(queue, idBase: 100);

        queue.Dropped(2);
        AckAll(queue, idBase: 100);

        queue.Complete(4);
        queue.CheckpointPosition().Should().Be((1L, (StreamId?)null));
    }

    [Fact]
    public void A_checkpoint_capped_by_a_drop_still_resumes_from_an_id_at_or_below_its_q()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 4; i++) AssignHeld(queue);

        queue.Dropped(3);
        AckAll(queue, idBase: 100);
        queue.Complete(1);

        queue.CheckpointPosition().Should().Be((1L, (StreamId?)new StreamId(101, 0)));
    }

    [Fact]
    public void A_frame_completed_after_a_hole_never_becomes_the_resume_id_of_the_checkpoint_it_caps()
    {
        var queue = Queue(Large);
        queue.Complete(AssignHeld(queue));
        AckAll(queue, idBase: 100);
        queue.Dropped(AssignHeld(queue));
        AckAll(queue, idBase: 100);

        queue.Complete(AssignHeld(queue));
        AckAll(queue, idBase: 100);

        queue.CheckpointPosition().Should().Be((1L, (StreamId?)new StreamId(101, 0)));
    }

    [Fact]
    public void The_lowest_sequence_number_dropped_is_the_one_that_caps_the_checkpoint()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 4; i++) Assign(queue);
        AckAll(queue, idBase: 100);
        queue.Complete(4);

        queue.Dropped(4);
        queue.CheckpointPosition().Q.Should().Be(3);

        queue.Dropped(2);
        queue.CheckpointPosition().Q.Should().Be(1);

        queue.Dropped(3);
        queue.CheckpointPosition().Q.Should().Be(1, "a higher drop never lifts a cap a lower one set");
    }

    [Fact]
    public void An_id_appended_beyond_the_completed_q_is_never_the_resume_id()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 4; i++) AssignHeld(queue);
        queue.Complete(2);
        AckAll(queue, idBase: 100);
        queue.Dropped(4);
        AckAll(queue, idBase: 100);

        queue.CheckpointPosition().Should().Be((2L, (StreamId?)new StreamId(102, 0)));
        queue.Complete(3);
        queue.CheckpointPosition().Should().Be((3L, (StreamId?)new StreamId(103, 0)));
    }

    [Fact]
    public void Sequence_numbers_that_never_reached_the_stream_leave_the_resume_id_at_the_last_appended_below_them()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 4; i++) AssignHeld(queue);

        queue.Complete(1);
        queue.Acknowledge(queue.Peek(10, Large), [(1, new StreamId(7, 0))]);
        queue.CheckpointPosition().Should().Be((1L, (StreamId?)new StreamId(7, 0)));

        queue.Complete(3);
        queue.Acknowledge(queue.Peek(10, Large), []);
        queue.CheckpointPosition().Should().Be((3L, (StreamId?)new StreamId(7, 0)));

        queue.Complete(4);
        queue.Acknowledge(queue.Peek(10, Large), [(4, new StreamId(9, 0))]);
        queue.CheckpointPosition().Should().Be((4L, (StreamId?)new StreamId(9, 0)));
    }

    [Fact]
    public void Forgotten_ids_are_never_returned_whether_completed_before_or_after()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 3; i++) AssignHeld(queue);
        queue.Complete(1);
        AckAll(queue);

        queue.ForgetAppendedIds();

        queue.CheckpointPosition().Should().Be((1L, (StreamId?)null));
        queue.Complete(3);
        queue.CheckpointPosition().Should().Be((3L, (StreamId?)null));
        AssignHeld(queue);
        queue.Complete(4);
        AckAll(queue);
        queue.CheckpointPosition().Should().Be((4L, (StreamId?)new StreamId(1004, 0)));
    }

    [Fact]
    public async Task A_checkpoint_position_read_while_pump_and_sink_race_never_names_an_id_past_its_q()
    {
        const int total = 20_000;
        var queue = Queue(Large);
        var inconsistent = 0;
        var nulls = 0;
        var done = 0;

        var reader = Task.Run(() =>
        {
            while (Volatile.Read(ref done) == 0)
            {
                var (q, id) = queue.CheckpointPosition();
                if (id is { } found && found.Milliseconds > q) Interlocked.Increment(ref inconsistent);
                if (q > 1 && id is null) Interlocked.Increment(ref nulls);
            }
        });
        for (var i = 1; i <= total; i++)
        {
            Assign(queue);
            AckAll(queue, idBase: 0);
            if (i > 2) queue.Complete(i - 2);
        }
        queue.Complete(total);
        Volatile.Write(ref done, 1);
        await reader;

        inconsistent.Should().Be(0);
        nulls.Should().Be(0, "every completed q above the first was appended, so there is always an id to resume from");
        queue.CheckpointPosition().Should().Be(((long)total, (StreamId?)new StreamId(total, 0)));
    }

    [Fact]
    public void The_id_map_stays_bounded_over_many_cycles()
    {
        var queue = Queue(Large);
        for (var i = 1; i <= 10_000; i++)
        {
            var q = Assign(queue);
            AckAll(queue);
            queue.Complete(q);
        }

        queue.RetainedIdCount.Should().BeLessThanOrEqualTo(1);
        queue.CheckpointPosition().Should().Be((10_000L, (StreamId?)new StreamId(11_000, 0)));
    }

    [Fact]
    public void The_pump_can_no_longer_run_ahead_of_the_sink_so_the_id_map_stays_empty()
    {
        var queue = Queue(Large);
        for (var i = 1; i <= 10_000; i++)
        {
            queue.Complete(AssignHeld(queue));
            AckAll(queue);
        }

        queue.RetainedIdCount.Should().Be(0, "an entry is appended only once its dispatch returned");
        queue.CheckpointPosition().Should().Be((10_000L, (StreamId?)new StreamId(11_000, 0)));
    }

    [Fact]
    public void The_id_map_is_bounded_when_dropped_dispatches_put_appended_ids_above_the_completed_q()
    {
        var queue = Queue(Large);
        for (var i = 1; i <= 10_000; i++)
        {
            AssignHeld(queue);
            queue.Dropped(i);
            AckAll(queue);
            if (i > 3) queue.Complete(i - 3);
        }

        queue.RetainedIdCount.Should().BeLessThanOrEqualTo(4);
    }

    [Fact]
    public void The_id_map_keeps_nothing_a_hole_has_already_excluded()
    {
        var queue = Queue(Large);
        queue.Complete(AssignHeld(queue));
        AckAll(queue, idBase: 100);

        for (var i = 0; i < 1_000; i++)
        {
            queue.Dropped(AssignHeld(queue));
            AckAll(queue, idBase: 100);
        }

        queue.RetainedIdCount.Should().Be(0, "no id at or above a hole can ever be a resume id, so none is kept");
        queue.CheckpointPosition().Should().Be((1L, (StreamId?)new StreamId(101, 0)));
    }

    [Fact]
    public void Ids_appended_after_the_sink_completed_them_keep_only_the_highest()
    {
        var queue = Queue(Large);
        for (var i = 0; i < 5; i++) Assign(queue);
        queue.Complete(5);

        AckAll(queue);

        queue.RetainedIdCount.Should().Be(0);
        queue.CheckpointPosition().Should().Be((5L, (StreamId?)new StreamId(1005, 0)));
    }

    [Fact]
    public async Task WhenReady_completes_once_the_entry_threshold_is_reached()
    {
        var queue = Queue(Large);
        var ready = queue.WhenReady(2, Large);

        Assign(queue);
        ready.IsCompleted.Should().BeFalse();
        Assign(queue);

        await ready;
        queue.WhenReady(2, Large).IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task WhenReady_completes_once_the_byte_threshold_is_reached()
    {
        var queue = Queue(Large);
        var ready = queue.WhenReady(100, DataCost(10) + 1);

        Assign(queue);
        ready.IsCompleted.Should().BeFalse();
        Assign(queue);

        await ready;
    }

    [Fact]
    public void WhenReady_hands_back_the_pending_wait_with_the_latest_thresholds()
    {
        var queue = Queue(Large);
        var first = queue.WhenReady(5, Large);
        var second = queue.WhenReady(1, Large);

        second.Should().BeSameAs(first);
        Assign(queue);
        first.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void Disposing_releases_a_pending_wait()
    {
        var queue = Queue(Large);
        var ready = queue.WhenReady(1, Large);

        queue.Dispose();

        ready.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task A_producer_and_a_consumer_running_together_append_every_q_once_in_order()
    {
        const int total = 20_000;
        var process = new ObservationProcessBudget(Large);
        var queue = new ObservationWriteQueue(Large, process);
        var appended = new List<long>(total);

        var producer = Task.Run(() =>
        {
            for (var i = 0; i < total; i++) Assign(queue);
        });
        var consumer = Task.Run(async () =>
        {
            while (appended.Count < total)
            {
                var taken = queue.Peek(7, DataCost(10) * 5);
                if (taken.Count == 0)
                {
                    await queue.WhenReady(1, Large).WaitAsync(TimeSpan.FromSeconds(30));
                    continue;
                }
                appended.AddRange(taken.Select(e => e.Q));
                queue.Acknowledge(taken, taken.Select(e => (e.Q, new StreamId(e.Q, 0))).ToList());
            }
        });
        await Task.WhenAll(producer, consumer);

        appended.Should().Equal(Enumerable.Range(1, total).Select(i => (long)i));
        queue.Count.Should().Be(0);
        queue.QueuedBytes.Should().Be(0);
        process.UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_producer_overrunning_small_budgets_never_reorders_or_repeats_q_and_leaks_no_bytes()
    {
        const int total = 20_000;
        var process = new ObservationProcessBudget(DataCost(10) * 50);
        var queue = new ObservationWriteQueue(DataCost(10) * 40, process);
        var appended = new List<ObservationEntry>();

        var producer = Task.Run(() =>
        {
            for (var i = 0; i < total; i++) Assign(queue);
        });
        while (!producer.IsCompleted || queue.Count > 0)
        {
            var taken = queue.Peek(7, DataCost(10) * 5);
            if (taken.Count == 0)
            {
                await Task.WhenAny(queue.WhenReady(1, Large), producer);
                continue;
            }
            appended.AddRange(taken);
            queue.Acknowledge(taken, taken.Select(e => (e.Q, new StreamId(e.Q, 0))).ToList());
        }
        await producer;

        appended.Select(e => e.Q).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        appended.Should().NotBeEmpty().And.OnlyContain(e => e.Drop == ObservationDrop.None ? e.Payload != null : e.Payload == null);
        appended[^1].Q.Should().BeLessThanOrEqualTo(total);
        queue.AssignedQ.Should().Be(total);
        queue.QueuedBytes.Should().Be(0);
        process.UsedBytes.Should().Be(0);
    }
}
