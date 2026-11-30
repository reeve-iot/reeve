using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationSessionChainTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private static readonly Guid P = Guid.NewGuid();
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid C = Guid.NewGuid();

    [Fact]
    public async Task The_first_session_opens_with_no_prior()
    {
        var opened = await Store.OpenAsync(Instance, A, null, "opt-1", force: false);

        opened.Status.Should().Be(ObservationOpenStatus.Opened);
        var marker = (await EntriesAsync()).Single();
        Field(marker, "g").Should().Be("open");
        Field(marker, "prior").Should().BeEmpty();
        Field(marker, "opt").Should().Be("opt-1");
    }

    [Fact]
    public async Task A_retried_open_returns_the_same_marker()
    {
        var first = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var retry = await Store.OpenAsync(Instance, A, first.Generation, "opt", force: false);

        retry.Should().Be(first);
        (await EntriesAsync()).Should().HaveCount(1);
    }

    [Fact]
    public async Task A_successor_waits_while_the_predecessor_is_open_and_marks_it_pending()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);

        var waiting = await Store.OpenAsync(Instance, B, null, "opt", force: false);

        waiting.Status.Should().Be(ObservationOpenStatus.Wait);
        (await EntriesAsync()).Should().HaveCount(1);
        var heartbeat = await Store.HeartbeatAsync(Instance, A, assignedQ: 0, paused: null, shareBytes: 8 * MiB);
        heartbeat.Pending.Should().BeTrue();
    }

    [Fact]
    public async Task A_successor_opens_at_once_over_a_live_session_that_replicates_nothing_and_records_it_unclean()
    {
        await Store.OpenAsync(Instance, A, null, ObservationOptIn.OffOpt, force: false);

        var opened = await Store.OpenAsync(Instance, B, null, "opt", force: false);

        opened.Status.Should().Be(ObservationOpenStatus.Opened);
        var marker = (await EntriesAsync()).Last();
        Field(marker, "s").Should().Be(B.ToString("N"));
        Field(marker, "prior").Should().Be(A.ToString("N"));
        Field(marker, "priorClosed").Should().Be("0");
        (await Store.CloseAsync(Instance, A, lastAssignedQ: 0)).Should().Be(ObservationWriteStatus.NotCurrent);
        (await Store.ReadCursorAsync(Instance))!.SessionId.Should().Be(B);
    }

    [Fact]
    public async Task A_session_that_replicates_nothing_waits_behind_a_live_replicating_predecessor()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);

        var waiting = await Store.OpenAsync(Instance, B, null, ObservationOptIn.OffOpt, force: false);

        waiting.Status.Should().Be(ObservationOpenStatus.Wait);
        (await EntriesAsync()).Should().HaveCount(1);
        (await Store.ReadCursorAsync(Instance))!.Pending.Should().Be(B.ToString("N"));
    }

    [Fact]
    public async Task An_older_registration_is_still_superseded_by_a_current_session_that_replicates_nothing()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        var waitA = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var waitB = await Store.OpenAsync(Instance, B, null, ObservationOptIn.OffOpt, force: false);
        await Store.CloseAsync(Instance, P, lastAssignedQ: 0);
        (await Store.OpenAsync(Instance, B, waitB.Generation, ObservationOptIn.OffOpt, force: false)).Status
            .Should().Be(ObservationOpenStatus.Opened);
        var entries = (await EntriesAsync()).Length;

        var retry = await Store.OpenAsync(Instance, A, waitA.Generation, "opt", force: false);

        retry.Status.Should().Be(ObservationOpenStatus.Superseded);
        (await Store.ReadCursorAsync(Instance))!.SessionId.Should().Be(B);
        (await EntriesAsync()).Should().HaveCount(entries);
    }

    [Fact]
    public async Task A_clean_close_lets_the_successor_open_with_a_clean_prior()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 2);

        var opened = await Store.OpenAsync(Instance, B, null, "opt", force: false);

        opened.Status.Should().Be(ObservationOpenStatus.Opened);
        var entries = await EntriesAsync();
        var close = entries[^2];
        Field(close, "g").Should().Be("close");
        Field(close, "s").Should().Be(A.ToString("N"));
        Field(close, "last").Should().Be("2");
        var marker = entries[^1];
        Field(marker, "prior").Should().Be(A.ToString("N"));
        Field(marker, "priorLastQ").Should().Be("2");
        Field(marker, "priorClosed").Should().Be("1");
    }

    [Fact]
    public async Task A_forced_open_over_a_live_predecessor_records_it_unclean()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);

        await Store.OpenAsync(Instance, B, null, "opt", force: true);

        Field((await EntriesAsync()).Last(), "priorClosed").Should().Be("0");
    }

    [Fact]
    public async Task A_close_whose_flush_was_cut_short_makes_the_successor_see_it_unclean()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 3, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 3);

        await Store.OpenAsync(Instance, B, null, "opt", force: false);

        Field((await EntriesAsync()).Last(), "priorClosed").Should().Be("0");
    }

    [Fact]
    public async Task A_second_close_with_a_higher_last_q_is_recorded_so_the_successor_sees_the_gap()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, Enumerable.Range(1, 10).Select(q => Data(q)).ToList(), assignedQ: 10, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 10);
        var closedAt = await Db.HashGetAsync(ObservationKeys.Cur(Instance), "closedAt");

        (await Store.CloseAsync(Instance, A, lastAssignedQ: 12)).Should().Be(ObservationWriteStatus.Ok);

        var entries = await EntriesAsync();
        entries.Where(e => Field(e, "g") == "close").Select(e => Field(e, "last")).Should().Equal("10", "12");
        var cursor = (await Store.ReadCursorAsync(Instance))!;
        cursor.ClosedLast.Should().Be(12);
        cursor.LastId.Should().Be(StreamId.Parse((string)entries[^1].Id!));
        (await Db.HashGetAsync(ObservationKeys.Cur(Instance), "closedAt")).Should().Be(closedAt);
        await Store.OpenAsync(Instance, B, null, "opt", force: false);
        Field((await EntriesAsync()).Last(), "priorClosed").Should().Be("0");
    }

    [Fact]
    public async Task An_equal_or_lower_re_close_adds_no_marker()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, Enumerable.Range(1, 10).Select(q => Data(q)).ToList(), assignedQ: 10, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 10);
        var count = (await EntriesAsync()).Length;

        (await Store.CloseAsync(Instance, A, lastAssignedQ: 10)).Should().Be(ObservationWriteStatus.Ok);
        (await Store.CloseAsync(Instance, A, lastAssignedQ: 4)).Should().Be(ObservationWriteStatus.Ok);

        (await EntriesAsync()).Should().HaveCount(count);
        (await Store.ReadCursorAsync(Instance))!.ClosedLast.Should().Be(10);
        await Store.OpenAsync(Instance, B, null, "opt", force: false);
        Field((await EntriesAsync()).Last(), "priorClosed").Should().Be("1");
    }

    [Fact]
    public async Task A_tainted_chain_makes_the_next_open_unclean_even_after_a_clean_close()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);

        (await Store.TaintAsync(Instance, sessionId: null)).Should().BeTrue();
        await Store.OpenAsync(Instance, B, null, "opt", force: false);

        Field((await EntriesAsync()).Last(), "priorClosed").Should().Be("0");
    }

    [Fact]
    public async Task Tainting_with_another_session_marks_the_chain()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);

        (await Store.TaintAsync(Instance, B)).Should().BeTrue();

        (await Store.ReadCursorAsync(Instance))!.Tainted.Should().Be(B.ToString("N"));
        await Store.OpenAsync(Instance, C, null, "opt", force: false);
        Field((await EntriesAsync()).Last(), "priorClosed").Should().Be("0");
    }

    [Fact]
    public async Task Tainting_with_the_current_session_is_a_no_op()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);

        (await Store.TaintAsync(Instance, A)).Should().BeFalse();
        await Store.OpenAsync(Instance, B, null, "opt", force: false);

        Field((await EntriesAsync()).Last(), "priorClosed").Should().Be("1");
    }

    [Fact]
    public async Task Repeating_a_wait_or_a_taint_that_changes_nothing_writes_nothing()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        var waiting = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.TaintAsync(Instance, B);
        var rev = await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev");

        (await Store.OpenAsync(Instance, A, waiting.Generation, "opt", force: false)).Should().Be(waiting);
        (await Store.TaintAsync(Instance, B)).Should().BeFalse("a chain that marker already tainted is not tainted again");

        (await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev")).Should().Be(rev);
    }

    [Fact]
    public async Task Rapid_successors_form_a_checkable_chain()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var waitB = await Store.OpenAsync(Instance, B, null, "opt", force: false);
        waitB.Status.Should().Be(ObservationOpenStatus.Wait);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);
        await Store.OpenAsync(Instance, B, waitB.Generation, "opt", force: false);
        var waitC = await Store.OpenAsync(Instance, C, null, "opt", force: false);
        waitC.Status.Should().Be(ObservationOpenStatus.Wait);
        await Store.CloseAsync(Instance, B, lastAssignedQ: 0);
        await Store.OpenAsync(Instance, C, waitC.Generation, "opt", force: false);

        var opens = (await EntriesAsync()).Where(e => Field(e, "g") == "open").ToList();
        opens.Select(e => Field(e, "s")).Should().Equal(A.ToString("N"), B.ToString("N"), C.ToString("N"));
        opens.Select(e => Field(e, "prior")).Should().Equal("", A.ToString("N"), B.ToString("N"));
    }

    [Fact]
    public async Task A_superseded_session_cannot_close_its_successor()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.OpenAsync(Instance, B, null, "opt", force: true);

        (await Store.CloseAsync(Instance, A, lastAssignedQ: 0)).Should().Be(ObservationWriteStatus.NotCurrent);

        (await Store.ReadCursorAsync(Instance))!.Closed.Should().BeFalse();
        (await EntriesAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_stale_waiter_cannot_displace_a_newer_waiter()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        var waitA = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var waitB = await Store.OpenAsync(Instance, B, null, "opt", force: false);
        waitB.Generation.Should().BeGreaterThan(waitA.Generation);

        (await Store.OpenAsync(Instance, A, waitA.Generation, "opt", force: false)).Status.Should().Be(ObservationOpenStatus.Superseded);
        await Store.CloseAsync(Instance, P, lastAssignedQ: 0);
        (await Store.OpenAsync(Instance, A, waitA.Generation, "opt", force: false)).Status.Should().Be(ObservationOpenStatus.Superseded);

        (await Store.ReadCursorAsync(Instance))!.Pending.Should().Be(B.ToString("N"));
        var opened = await Store.OpenAsync(Instance, B, waitB.Generation, "opt", force: false);
        opened.Status.Should().Be(ObservationOpenStatus.Opened);
        opened.Generation.Should().Be(waitB.Generation);
        (await EntriesAsync()).Where(e => Field(e, "g") == "open").Select(e => Field(e, "s"))
            .Should().Equal(P.ToString("N"), B.ToString("N"));
    }

    [Fact]
    public async Task A_waiter_older_than_the_current_session_is_superseded()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        var waitA = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var waitB = await Store.OpenAsync(Instance, B, null, "opt", force: false);
        await Store.CloseAsync(Instance, P, lastAssignedQ: 0);
        await Store.OpenAsync(Instance, B, waitB.Generation, "opt", force: false);

        var retry = await Store.OpenAsync(Instance, A, waitA.Generation, "opt", force: false);

        retry.Status.Should().Be(ObservationOpenStatus.Superseded);
        (await Store.ReadCursorAsync(Instance))!.Pending.Should().BeEmpty();
    }

    [Fact]
    public async Task A_force_by_an_older_generation_is_refused()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        var waitA = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.OpenAsync(Instance, B, null, "opt", force: false);
        var entries = (await EntriesAsync()).Length;

        var forced = await Store.OpenAsync(Instance, A, waitA.Generation, "opt", force: true);

        forced.Status.Should().Be(ObservationOpenStatus.Superseded);
        (await Store.ReadCursorAsync(Instance))!.SessionId.Should().Be(P);
        (await EntriesAsync()).Should().HaveCount(entries);
    }

    [Fact]
    public async Task A_session_whose_cursor_was_lost_reopens_with_its_generation_and_newcomers_still_outrank_it()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        await Db.KeyDeleteAsync(ObservationKeys.Cur(Instance));

        var reopened = await Store.OpenAsync(Instance, A, 5, "opt", force: false);

        reopened.Status.Should().Be(ObservationOpenStatus.Opened);
        reopened.Generation.Should().Be(5);
        (await Store.ReadCursorAsync(Instance))!.Generation.Should().Be(5);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);
        var fresh = await Store.OpenAsync(Instance, B, null, "opt", force: false);
        fresh.Status.Should().Be(ObservationOpenStatus.Opened);
        fresh.Generation.Should().BeGreaterThan(5);
    }

    [Fact]
    public async Task Repeated_first_calls_for_a_waiting_session_share_one_generation()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);

        var first = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var again = await Store.OpenAsync(Instance, A, null, "opt", force: false);

        first.Status.Should().Be(ObservationOpenStatus.Wait);
        again.Should().Be(first);
    }

    [Fact]
    public async Task A_waiter_whose_reply_was_lost_cannot_outrank_a_later_waiter()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        var waitA = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var waitC = await Store.OpenAsync(Instance, C, null, "opt", force: false);
        waitC.Generation.Should().BeGreaterThan(waitA.Generation);

        (await Store.OpenAsync(Instance, A, null, "opt", force: false)).Status.Should().Be(ObservationOpenStatus.Superseded);

        (await Store.ReadCursorAsync(Instance))!.Pending.Should().Be(C.ToString("N"));
        await Store.CloseAsync(Instance, P, lastAssignedQ: 0);
        var opened = await Store.OpenAsync(Instance, C, null, "opt", force: false);
        opened.Status.Should().Be(ObservationOpenStatus.Opened);
        opened.Generation.Should().Be(waitC.Generation);
    }

    [Fact]
    public async Task A_stale_waiters_generation_outlives_its_successors_open()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var waitB = await Store.OpenAsync(Instance, B, null, "opt", force: false);
        await Store.CloseAsync(Instance, P, lastAssignedQ: 0);
        await Store.OpenAsync(Instance, B, waitB.Generation, "opt", force: false);

        var retry = await Store.OpenAsync(Instance, A, null, "opt", force: false);

        retry.Status.Should().Be(ObservationOpenStatus.Superseded);
        (await Store.ReadCursorAsync(Instance))!.Pending.Should().BeEmpty();
    }

    [Fact]
    public async Task After_the_cursor_is_lost_a_fresh_registration_still_outranks_a_stale_waiter()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        var waitA = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Task.Delay(5);
        await Db.KeyDeleteAsync(ObservationKeys.Cur(Instance));

        var fresh = await Store.OpenAsync(Instance, B, null, "opt", force: false);

        fresh.Status.Should().Be(ObservationOpenStatus.Opened);
        fresh.Generation.Should().BeGreaterThan(waitA.Generation);
        (await Store.OpenAsync(Instance, A, waitA.Generation, "opt", force: false)).Status.Should().Be(ObservationOpenStatus.Superseded);
    }

    [Fact]
    public async Task A_waiter_with_a_higher_explicit_generation_raises_the_floor_for_newcomers()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        var future = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        (await Store.OpenAsync(Instance, A, future, "opt", force: false)).Status.Should().Be(ObservationOpenStatus.Wait);

        var newcomer = await Store.OpenAsync(Instance, C, null, "opt", force: false);

        newcomer.Status.Should().Be(ObservationOpenStatus.Wait);
        newcomer.Generation.Should().BeGreaterThan(future);
    }

    [Fact]
    public async Task Successors_racing_for_a_just_closed_predecessor_open_exactly_once()
    {
        for (var round = 0; round < 20; round++)
        {
            var instance = Guid.NewGuid();
            try
            {
                await Store.OpenAsync(instance, P, null, "opt", force: false);
                await Store.CloseAsync(instance, P, lastAssignedQ: 0);

                var results = await Task.WhenAll(
                    Task.Run(() => Store.OpenAsync(instance, A, null, "opt", force: false)),
                    Task.Run(() => Store.OpenAsync(instance, B, null, "opt", force: false)));

                results.Count(r => r.Status == ObservationOpenStatus.Opened).Should().Be(1, "round {0}", round);
                var entries = await Db.StreamRangeAsync(ObservationKeys.Stream(instance));
                entries.SkipWhile(e => Field(e, "g") != "close").Count(e => (string?)e["g"] == "open").Should().Be(1, "round {0}", round);
            }
            finally
            {
                await Db.KeyDeleteAsync(ObservationKeys.All(instance));
            }
        }
    }

    [Fact]
    public async Task An_open_without_a_cursor_continues_after_the_streams_last_generated_id()
    {
        var future = new StreamId(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), 7);
        await Db.StreamAddAsync(ObservationKeys.Stream(Instance), [new("g", "close"), new("s", P.ToString("N"))], future.ToString());
        await Db.StreamTrimAsync(ObservationKeys.Stream(Instance), 0);

        var opened = await Store.OpenAsync(Instance, A, null, "opt", force: false);

        opened.OpenId.Milliseconds.Should().BeGreaterThan(future.Milliseconds);
        opened.OpenId.Sequence.Should().Be(0);
        var cursor = (await Store.ReadCursorAsync(Instance))!;
        cursor.OpenId.Should().Be(opened.OpenId);
        cursor.LastId.Should().Be(opened.OpenId);
        StreamId.Parse((string)(await EntriesAsync()).Single().Id!).Should().Be(opened.OpenId);
    }

    [Fact]
    public async Task A_stream_holding_an_entry_past_the_cursors_last_id_fails_the_write_instead_of_reporting_it()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var future = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        await Db.StreamAddAsync(ObservationKeys.Stream(Instance), [new("g", "close"), new("s", P.ToString("N"))], $"{future}-0");

        var append = () => Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        var close = () => Store.CloseAsync(Instance, A, lastAssignedQ: 2);

        (await append.Should().ThrowAsync<ObservationStoreCorruptionException>()).Which.InstanceId.Should().Be(Instance);
        (await close.Should().ThrowAsync<ObservationStoreCorruptionException>()).Which.Operation.Should().Be("close");
        (await EntriesAsync()).Should().NotContain(e => (string?)e["q"] == "2");
    }

    [Fact]
    public async Task A_close_whose_marker_was_refused_writes_it_once_the_cursor_is_repaired()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var future = new StreamId(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), 3);
        await Db.ExecuteAsync("XSETID", (string)ObservationKeys.Stream(Instance)!, future.ToString());
        var close = () => Store.CloseAsync(Instance, A, lastAssignedQ: 4);
        (await close.Should().ThrowAsync<ObservationStoreCorruptionException>()).Which.Committed.Should().BeTrue();
        (await EntriesAsync()).Should().NotContain(e => (string?)e["g"] == "close");

        (await Store.RepairAsync(Instance)).Should().BeTrue();
        (await Store.CloseAsync(Instance, A, lastAssignedQ: 4)).Should().Be(ObservationWriteStatus.Ok);
        (await Store.CloseAsync(Instance, A, lastAssignedQ: 4)).Should().Be(ObservationWriteStatus.Ok);

        var closes = (await EntriesAsync()).Where(e => (string?)e["g"] == "close").ToList();
        closes.Should().ContainSingle();
        Field(closes[0], "last").Should().Be("4");
        StreamId.Parse(closes[0].Id!).Should().BeGreaterThan(future);
    }

    [Fact]
    public async Task A_cursor_without_a_valid_last_id_fails_a_close_before_writing_anything()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Db.HashSetAsync(ObservationKeys.Cur(Instance), "lastId", "not-an-id");
        var rev = await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev");

        var close = () => Store.CloseAsync(Instance, A, lastAssignedQ: 1);

        (await close.Should().ThrowAsync<ObservationStoreCorruptionException>()).Which.Committed.Should().BeFalse();
        (await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev")).Should().Be(rev);
    }

    [Fact]
    public async Task The_cursor_reflects_the_open_session()
    {
        var opened = await Store.OpenAsync(Instance, A, null, "opt-x", force: false);

        var cursor = await Store.ReadCursorAsync(Instance);

        cursor.Should().NotBeNull();
        cursor!.SessionId.Should().Be(A);
        cursor.Generation.Should().Be(opened.Generation);
        cursor.OpenId.Should().Be(opened.OpenId);
        cursor.Opt.Should().Be("opt-x");
        cursor.Closed.Should().BeFalse();
    }

    [Fact]
    public async Task The_cursor_reports_when_the_session_closed_and_a_re_close_keeps_that_time()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        (await Store.ReadCursorAsync(Instance))!.ClosedAt.Should().BeNull();

        await Store.CloseAsync(Instance, A, lastAssignedQ: 1);
        var closedAt = (await Store.ReadCursorAsync(Instance))!.ClosedAt;
        await Task.Delay(20);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 2);

        closedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30));
        (await Store.ReadCursorAsync(Instance))!.ClosedAt.Should().Be(closedAt);
    }

    [Fact]
    public async Task The_cursor_reports_the_generation_of_the_waiting_successor()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        (await Store.ReadCursorAsync(Instance))!.PendingGeneration.Should().BeNull();

        var waiting = await Store.OpenAsync(Instance, A, null, "opt", force: false);

        (await Store.ReadCursorAsync(Instance))!.PendingGeneration.Should().Be(waiting.Generation);
    }

    [Fact]
    public async Task A_successor_inherits_nothing_from_its_predecessors_cursor()
    {
        await Store.OpenAsync(Instance, A, null, "opt-a", force: false);
        await Store.AppendAsync(Instance, A, [Data(1, payloadBytes: 500)], assignedQ: 4, shareBytes: 8 * MiB);
        await Store.HeartbeatAsync(Instance, A, assignedQ: 4, paused: "watermark", shareBytes: 8 * MiB);
        var waiting = await Store.OpenAsync(Instance, B, null, "opt-b", force: false);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 4);
        await Store.TaintAsync(Instance, sessionId: null);

        var opened = await Store.OpenAsync(Instance, B, waiting.Generation, "opt-b", force: false);

        (await Store.ReadCursorAsync(Instance)).Should().BeEquivalentTo(new
        {
            SessionId = B,
            opened.Generation,
            opened.OpenId,
            LastId = opened.OpenId,
            LastQ = 0L,
            HighWaterQ = 0L,
            Closed = false,
            ClosedLast = (long?)null,
            ClosedAt = (DateTimeOffset?)null,
            Tainted = "",
            Pending = "",
            PendingGeneration = (long?)null,
            Paused = "",
            MaxEntryBytes = 0L,
            Opt = "opt-b",
        });
        ((string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "pendingGen")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_partial_cursor_reads_as_absent()
    {
        await Db.HashSetAsync(ObservationKeys.Cur(Instance), [new("s", A.ToString("N")), new("lastQ", "3")]);

        (await Store.ReadCursorAsync(Instance)).Should().BeNull();
    }

    [Fact]
    public async Task A_reservation_ranks_a_registration_by_when_it_reserved_not_by_when_it_opens()
    {
        var reservedA = await Store.ReserveGenerationAsync(Instance, A);
        var reservedB = await Store.ReserveGenerationAsync(Instance, B);
        reservedB.Should().BeGreaterThan(reservedA, "a later reservation outranks an earlier one even within a millisecond");
        (await Store.ReserveGenerationAsync(Instance, A)).Should().Be(reservedA, "a repeated reservation returns the memo");

        var openedB = await Store.OpenAsync(Instance, B, reservedB, "opt", force: false);
        var lateA = await Store.OpenAsync(Instance, A, reservedA, "opt", force: false);

        openedB.Status.Should().Be(ObservationOpenStatus.Opened);
        openedB.Generation.Should().Be(reservedB);
        lateA.Status.Should().Be(ObservationOpenStatus.Superseded);
        (await Store.ReadCursorAsync(Instance))!.Pending.Should().BeEmpty();
        Field((await EntriesAsync()).Single(), "s").Should().Be(B.ToString("N"));
    }

    [Fact]
    public async Task A_reservation_alone_opens_nothing_and_a_session_that_never_opens_is_forgotten_once_dormant()
    {
        await Store.ReserveGenerationAsync(Instance, A);

        (await Store.ReadCursorAsync(Instance)).Should().BeNull("no session has opened");
        (await EntriesAsync()).Should().BeEmpty();
        (await Store.ForgetAsync(Instance, TimeSpan.FromHours(1))).Should().BeFalse();
        await Task.Delay(50);
        (await Store.ForgetAsync(Instance, TimeSpan.FromMilliseconds(10))).Should().BeTrue();
        (await Db.KeyExistsAsync(ObservationKeys.All(Instance))).Should().Be(0);
    }

    [Fact]
    public async Task Reserving_beside_a_live_session_leaves_it_writing_and_the_reservation_waits_behind_it()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        var reserved = await Store.ReserveGenerationAsync(Instance, A);

        (await Store.AppendAsync(Instance, P, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB)).Status.Should().Be(ObservationWriteStatus.Ok);
        (await Store.HeartbeatAsync(Instance, P, assignedQ: 1, paused: null, shareBytes: 8 * MiB)).Pending.Should().BeFalse();
        var waiting = await Store.OpenAsync(Instance, A, reserved, "opt", force: false);

        waiting.Should().Be(new ObservationOpenResult(ObservationOpenStatus.Wait, StreamId.Zero, reserved, false));
        (await Store.ReadCursorAsync(Instance))!.PendingGeneration.Should().Be(reserved);
    }

    [Fact]
    public async Task A_waiter_withdraws_only_its_own_pending_and_a_withdrawal_that_changes_nothing_writes_nothing()
    {
        await Store.OpenAsync(Instance, P, null, "opt", force: false);
        await Store.OpenAsync(Instance, A, null, "opt", force: false);

        (await Store.WithdrawPendingAsync(Instance, B)).Should().BeFalse();
        (await Store.ReadCursorAsync(Instance))!.Pending.Should().Be(A.ToString("N"));

        (await Store.WithdrawPendingAsync(Instance, A)).Should().BeTrue();
        var cursor = (await Store.ReadCursorAsync(Instance))!;
        cursor.Pending.Should().BeEmpty();
        cursor.PendingGeneration.Should().BeNull();
        (await Store.HeartbeatAsync(Instance, P, assignedQ: 0, paused: null, shareBytes: 8 * MiB)).Pending.Should().BeFalse();

        var rev = await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev");
        (await Store.WithdrawPendingAsync(Instance, A)).Should().BeFalse();
        (await Db.HashGetAsync(ObservationKeys.Cur(Instance), "rev")).Should().Be(rev);
    }
}
