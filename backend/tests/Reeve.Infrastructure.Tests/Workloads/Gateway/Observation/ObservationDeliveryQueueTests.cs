using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationDeliveryQueueTests
{
    private const long Large = long.MaxValue / 4;
    private static readonly Guid Session = Guid.NewGuid();

    private static ObservationStreamEntry Entry(long q, string payload = "{\"a\":1}") =>
        new(new StreamId(1000 + q, 0), ObservationEntryKind.Data, Session, q, "state", $"m{q}", 1_726_531_200_000 + q,
            ObservationDrop.None, payload, null);

    private static long Cost(long q) => ObservationDeliveryQueue.Cost(Entry(q));

    private static ObservationDeliveryQueue Queue(long capacity = Large, ObservationProcessBudget? process = null) =>
        new(capacity, process ?? new ObservationProcessBudget(Large));

    private static async Task<IReadOnlyList<ObservationDelivery>> DrainAsync(ObservationDeliveryQueue queue)
    {
        var taken = new List<ObservationDelivery>();
        while (queue.Count > 0)
        {
            var delivery = await queue.DequeueAsync(CancellationToken.None);
            taken.Add(delivery!.Value);
        }

        return taken;
    }

    [Fact]
    public async Task An_item_taken_before_a_clear_belongs_to_a_queue_that_is_gone()
    {
        var queue = Queue();
        queue.TryEnqueue(Entry(1));
        var stale = await queue.DequeueAsync(CancellationToken.None);
        stale!.Value.Generation.Should().Be(queue.Generation);

        queue.Clear();

        stale.Value.Generation.Should().NotBe(queue.Generation);
        queue.TryEnqueue(Entry(2));
        var fresh = await queue.DequeueAsync(CancellationToken.None);
        fresh!.Value.Generation.Should().Be(queue.Generation, "what was queued after the clear is the queue that stands");
    }

    [Fact]
    public async Task An_entry_comes_back_whole()
    {
        var queue = Queue();
        var entry = Entry(7);

        queue.TryEnqueue(entry).Should().Be(ObservationEnqueueResult.Enqueued);

        var delivery = await queue.DequeueAsync(CancellationToken.None);
        delivery.Should().NotBeNull();
        delivery!.Value.Entry.Should().BeSameAs(entry);
        delivery.Value.Gap.Should().BeNull();
        queue.Count.Should().Be(0);
        queue.QueuedBytes.Should().Be(0);
    }

    [Fact]
    public async Task Gaps_travel_in_order_with_the_entries()
    {
        var queue = Queue();

        queue.TryEnqueue(Entry(1));
        queue.EnqueueGap(ObservationGapReason.WriterPaused);
        queue.TryEnqueue(Entry(2));
        queue.EnqueueGap(ObservationGapReason.SequenceJump);
        queue.EnqueueGap(ObservationGapReason.TrimmedPast);
        queue.TryEnqueue(Entry(3));

        var taken = await DrainAsync(queue);
        taken.Select(d => d.Entry?.Q).Should().Equal(1, null, 2, null, null, 3);
        taken.Select(d => d.Gap).Should().Equal(null, ObservationGapReason.WriterPaused, null, ObservationGapReason.SequenceJump,
            ObservationGapReason.TrimmedPast, null);
    }

    [Fact]
    public void The_same_gap_repeated_at_the_tail_is_queued_once()
    {
        var queue = Queue(capacity: Cost(1) + ObservationDeliveryQueue.GapBytes);

        queue.EnqueueGap(ObservationGapReason.ColdStart);
        queue.EnqueueGap(ObservationGapReason.ColdStart);

        queue.Count.Should().Be(1);
        queue.QueuedBytes.Should().Be(ObservationDeliveryQueue.GapBytes, "a queued gap is charged for the room it takes");
        queue.TryEnqueue(Entry(1)).Should().Be(ObservationEnqueueResult.Enqueued);
        queue.QueuedBytes.Should().Be(Cost(1) + ObservationDeliveryQueue.GapBytes);
    }

    [Fact]
    public async Task A_gap_repeated_around_an_entry_is_queued_again()
    {
        var queue = Queue();

        queue.EnqueueGap(ObservationGapReason.ChainBroken);
        queue.TryEnqueue(Entry(1));
        queue.EnqueueGap(ObservationGapReason.ChainBroken);

        var taken = await DrainAsync(queue);
        taken.Select(d => d.Gap).Should().Equal(ObservationGapReason.ChainBroken, null, ObservationGapReason.ChainBroken);
    }

    [Fact]
    public void A_run_of_differing_gaps_stops_growing_the_queue_once_its_room_is_gone()
    {
        var process = new ObservationProcessBudget(Large);
        var queue = Queue(capacity: 4 * ObservationDeliveryQueue.GapBytes, process: process);
        var reasons = new[]
        {
            ObservationGapReason.ChainBroken, ObservationGapReason.SequenceJump, ObservationGapReason.TrimmedPast,
            ObservationGapReason.ColdStart,
        };

        for (var i = 0; i < 400; i++) queue.EnqueueGap(reasons[i % reasons.Length]);

        queue.Count.Should().BeLessThanOrEqualTo(5);
        queue.QueuedBytes.Should().BeLessThanOrEqualTo(4 * ObservationDeliveryQueue.GapBytes);
        process.UsedBytes.Should().Be(queue.QueuedBytes);
    }

    [Fact]
    public async Task Overflow_drops_the_oldest_entries_and_yields_one_gap_in_their_place()
    {
        var queue = Queue(capacity: Cost(1) * 2);
        queue.TryEnqueue(Entry(1)).Should().Be(ObservationEnqueueResult.Enqueued);
        queue.TryEnqueue(Entry(2)).Should().Be(ObservationEnqueueResult.Enqueued);

        queue.TryEnqueue(Entry(3)).Should().Be(ObservationEnqueueResult.EnqueuedWithLoss, "the queue was full");

        var taken = await DrainAsync(queue);
        taken.Select(d => d.Gap).Should().Equal(ObservationGapReason.ReaderOverflow, null, null);
        taken.Select(d => d.Entry?.Q).Should().Equal(new long?[] { null, 2, 3 }, "the gap sits where the dropped entry was");
    }

    [Fact]
    public async Task A_run_of_overflows_yields_one_gap_and_a_clean_enqueue_starts_a_new_run()
    {
        var queue = Queue(capacity: Cost(1));
        queue.TryEnqueue(Entry(1)).Should().Be(ObservationEnqueueResult.Enqueued);

        queue.TryEnqueue(Entry(2)).Should().Be(ObservationEnqueueResult.EnqueuedWithLoss);
        queue.TryEnqueue(Entry(3)).Should().Be(ObservationEnqueueResult.EnqueuedWithLoss);
        queue.TryEnqueue(Entry(4)).Should().Be(ObservationEnqueueResult.EnqueuedWithLoss);

        var overflowed = await DrainAsync(queue);
        overflowed.Count(d => d.Gap == ObservationGapReason.ReaderOverflow).Should().Be(1, "one gap covers the run");
        overflowed[^1].Entry!.Q.Should().Be(4);

        queue.TryEnqueue(Entry(5)).Should().Be(ObservationEnqueueResult.Enqueued);
        queue.TryEnqueue(Entry(6)).Should().Be(ObservationEnqueueResult.EnqueuedWithLoss);
        var second = await DrainAsync(queue);
        second.Count(d => d.Gap == ObservationGapReason.ReaderOverflow).Should().Be(1, "the clean enqueue started a new run");
    }

    [Fact]
    public async Task An_entry_larger_than_the_whole_queue_is_refused_without_dropping_what_is_queued()
    {
        var queue = Queue(capacity: Cost(1) + 10);
        queue.TryEnqueue(Entry(1)).Should().Be(ObservationEnqueueResult.Enqueued);

        queue.TryEnqueue(Entry(2, new string('x', 4096))).Should().Be(ObservationEnqueueResult.Dropped);

        var taken = await DrainAsync(queue);
        taken.Select(d => d.Entry?.Q).Should().Equal(1, null);
        taken[^1].Gap.Should().Be(ObservationGapReason.ReaderOverflow, "the hole is after what is still queued");
    }

    [Fact]
    public async Task A_queued_gap_is_never_dropped_to_make_room()
    {
        var queue = Queue(capacity: Cost(1) + ObservationDeliveryQueue.GapBytes);
        queue.EnqueueGap(ObservationGapReason.TrimmedPast);
        queue.TryEnqueue(Entry(1)).Should().Be(ObservationEnqueueResult.Enqueued);

        queue.TryEnqueue(Entry(2)).Should().Be(ObservationEnqueueResult.EnqueuedWithLoss);

        var taken = await DrainAsync(queue);
        taken.Select(d => d.Gap).Should().Equal(ObservationGapReason.TrimmedPast, ObservationGapReason.ReaderOverflow, null);
        taken[^1].Entry!.Q.Should().Be(2);
    }

    [Fact]
    public void The_process_budget_bounds_every_queue_of_the_reader_together()
    {
        var process = new ObservationProcessBudget(Cost(1) * 2);
        var first = Queue(process: process);
        var second = Queue(process: process);
        first.TryEnqueue(Entry(1)).Should().Be(ObservationEnqueueResult.Enqueued);
        first.TryEnqueue(Entry(2)).Should().Be(ObservationEnqueueResult.Enqueued);

        second.TryEnqueue(Entry(3)).Should().Be(ObservationEnqueueResult.Dropped,
            "another instance's queue holds the process budget");

        second.Count.Should().Be(1, "only the overflow gap is queued");
        second.QueuedBytes.Should().Be(0);
        process.UsedBytes.Should().Be(Cost(1) * 2);
    }

    [Fact]
    public async Task Dequeuing_releases_the_bytes_an_entry_held()
    {
        var process = new ObservationProcessBudget(Large);
        var queue = Queue(process: process);
        queue.TryEnqueue(Entry(1));
        queue.TryEnqueue(Entry(2));
        queue.QueuedBytes.Should().Be(Cost(1) * 2);

        await queue.DequeueAsync(CancellationToken.None);

        queue.QueuedBytes.Should().Be(Cost(2));
        process.UsedBytes.Should().Be(Cost(2));
        await queue.DequeueAsync(CancellationToken.None);
        queue.QueuedBytes.Should().Be(0);
        process.UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_clear_says_whether_it_dropped_work_and_which_generation_stands_after_it()
    {
        var queue = Queue();
        queue.Clear().Stranded.Should().BeFalse("an idle queue drops nothing");
        queue.TryEnqueue(Entry(1));
        queue.TryEnqueue(Entry(2));
        await queue.DequeueAsync(CancellationToken.None);

        var (stranded, generation) = queue.Clear();

        stranded.Should().BeTrue("one item was queued and one was being delivered");
        generation.Should().Be(queue.Generation);
        queue.Finished();
        queue.Clear().Stranded.Should().BeFalse("nothing is left once the delivery ended");
    }

    [Fact]
    public void Clearing_releases_everything_and_ends_the_overflow_run()
    {
        var process = new ObservationProcessBudget(Large);
        var queue = Queue(capacity: Cost(1), process: process);
        queue.TryEnqueue(Entry(1));
        queue.TryEnqueue(Entry(2)).Should().Be(ObservationEnqueueResult.EnqueuedWithLoss);

        queue.Clear();

        queue.Count.Should().Be(0);
        queue.QueuedBytes.Should().Be(0);
        process.UsedBytes.Should().Be(0);
        queue.TryEnqueue(Entry(3)).Should().Be(ObservationEnqueueResult.Enqueued);
        queue.TryEnqueue(Entry(4)).Should().Be(ObservationEnqueueResult.EnqueuedWithLoss);
        queue.Count.Should().Be(2, "the run that the clear ended reports its own gap");
    }

    [Fact]
    public async Task A_dequeue_of_an_empty_queue_waits_until_something_is_queued()
    {
        var queue = Queue();

        var waiting = queue.DequeueAsync(CancellationToken.None).AsTask();

        waiting.IsCompleted.Should().BeFalse();
        queue.Clear();
        waiting.IsCompleted.Should().BeFalse("clearing an empty queue delivers nothing");
        queue.TryEnqueue(Entry(9));
        var delivery = await waiting.WaitAsync(TimeSpan.FromSeconds(20));
        delivery!.Value.Entry!.Q.Should().Be(9);
    }

    [Fact]
    public async Task A_dequeue_waiting_for_a_gap_completes_when_one_is_queued()
    {
        var queue = Queue();

        var waiting = queue.DequeueAsync(CancellationToken.None).AsTask();
        queue.EnqueueGap(ObservationGapReason.RedisRestarted);

        var delivery = await waiting.WaitAsync(TimeSpan.FromSeconds(20));
        delivery!.Value.Gap.Should().Be(ObservationGapReason.RedisRestarted);
        delivery.Value.Entry.Should().BeNull();
    }

    [Fact]
    public async Task What_a_consumer_took_stays_outstanding_until_it_says_it_is_finished()
    {
        var queue = Queue();
        queue.TryEnqueue(Entry(1));

        (await queue.DequeueAsync(CancellationToken.None)).Should().NotBeNull();

        queue.Count.Should().Be(0);
        queue.Outstanding.Should().Be(1, "the entry is with the plugin, so nothing may call the queue drained");

        queue.Finished();

        queue.Outstanding.Should().Be(0);
    }

    [Fact]
    public async Task A_clear_leaves_what_a_consumer_still_holds_outstanding()
    {
        var queue = Queue();
        queue.TryEnqueue(Entry(1));
        queue.TryEnqueue(Entry(2));
        (await queue.DequeueAsync(CancellationToken.None)).Should().NotBeNull();

        queue.Clear();

        queue.Outstanding.Should().Be(1);
    }

    [Fact]
    public async Task A_cancelled_dequeue_gives_back_nothing_and_leaves_the_queue_alone()
    {
        var queue = Queue();
        using var cts = new CancellationTokenSource();
        var waiting = queue.DequeueAsync(cts.Token).AsTask();

        await cts.CancelAsync();

        (await waiting.WaitAsync(TimeSpan.FromSeconds(20))).Should().BeNull();
        queue.TryEnqueue(Entry(1));
        queue.Count.Should().Be(1, "the cancelled wait consumed nothing");
        (await queue.DequeueAsync(CancellationToken.None))!.Value.Entry!.Q.Should().Be(1);
    }

    [Fact]
    public async Task A_dequeue_on_an_already_cancelled_token_gives_back_nothing()
    {
        var queue = Queue();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        queue.TryEnqueue(Entry(1));

        (await queue.DequeueAsync(cts.Token)).Should().BeNull();

        queue.Count.Should().Be(1);
    }

    [Fact]
    public async Task The_applied_position_follows_the_deliveries_that_have_finished_and_never_passes_a_queued_one()
    {
        var queue = Queue();
        queue.TryEnqueue(Entry(1), new ObservationPosition(Session, 1));
        queue.TryEnqueue(Entry(2), new ObservationPosition(Session, 2));
        queue.Cover(new ObservationPosition(Session, 2));
        var first = (await queue.DequeueAsync(CancellationToken.None))!.Value;

        queue.Applied.Should().Be(default(ObservationPosition), "nothing has finished");
        queue.Finished(first);
        queue.Applied.Should().Be(new ObservationPosition(Session, 1), "the second entry is still queued");
        var second = (await queue.DequeueAsync(CancellationToken.None))!.Value;
        queue.Finished(second);

        queue.Applied.Should().Be(new ObservationPosition(Session, 2));
    }

    [Fact]
    public async Task An_empty_queue_has_applied_whatever_the_reader_has_covered()
    {
        var queue = Queue();
        queue.TryEnqueue(Entry(1), new ObservationPosition(Session, 1));
        var taken = (await queue.DequeueAsync(CancellationToken.None))!.Value;
        queue.Cover(new ObservationPosition(Session, 5));

        queue.Applied.Should().Be(default(ObservationPosition), "an entry is still with the plugin");
        queue.Finished(taken);

        queue.Applied.Should().Be(new ObservationPosition(Session, 5), "the entries after it were read and never queued");
    }

    [Fact]
    public async Task The_applied_position_does_not_fall_back_when_a_delivery_ends_before_the_read_is_covered()
    {
        var queue = Queue();
        queue.Cover(new ObservationPosition(Session, 10));
        queue.TryEnqueue(Entry(11), new ObservationPosition(Session, 11));
        var taken = (await queue.DequeueAsync(CancellationToken.None))!.Value;

        queue.Finished(taken);

        queue.Applied.Should().Be(new ObservationPosition(Session, 11), "the entry was read and delivered; the cover is still behind");
    }

    [Fact]
    public async Task The_applied_position_of_a_new_session_does_not_fall_back_to_the_old_sessions_cover()
    {
        var queue = Queue();
        var next = Guid.NewGuid();
        queue.Cover(new ObservationPosition(Session, 10));
        queue.TryEnqueue(Entry(1), new ObservationPosition(next, 1));
        var taken = (await queue.DequeueAsync(CancellationToken.None))!.Value;

        queue.Finished(taken);

        queue.Applied.Should().Be(new ObservationPosition(next, 1), "the old session's number says nothing about the new session");
    }

    [Fact]
    public async Task A_delivery_of_a_cleared_generation_that_finishes_later_does_not_move_the_applied_position()
    {
        var queue = Queue();
        queue.TryEnqueue(Entry(1), new ObservationPosition(Session, 1));
        var stale = (await queue.DequeueAsync(CancellationToken.None))!.Value;
        var checkpoint = new ObservationPosition(Guid.NewGuid(), 40);

        queue.ClearTo(checkpoint);
        queue.Applied.Should().Be(checkpoint);
        queue.TryEnqueue(Entry(41), new ObservationPosition(checkpoint.Session, 41));
        queue.Finished(stale);

        queue.Applied.Should().Be(checkpoint, "the stale delivery is of a queue that is gone and a newer entry is queued");
    }
}
