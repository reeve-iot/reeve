using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationAppendTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid C = Guid.NewGuid();

    [Fact]
    public async Task Appended_entries_follow_the_open_marker_in_order_with_their_fields()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);

        var result = await Store.AppendAsync(Instance, A, [Data(1, kind: "state"), Dropped(2, ObservationDrop.TooLarge), Data(3)],
            assignedQ: 3, shareBytes: 8 * MiB);

        result.Status.Should().Be(ObservationWriteStatus.Ok);
        result.Ids.Select(x => x.Q).Should().Equal(1, 2, 3);
        var entries = await EntriesAsync();
        entries.Select(e => e.Id.ToString()).Skip(1).Should().Equal(result.Ids.Select(x => x.Id.ToString()));
        Field(entries[1], "s").Should().Be(A.ToString("N"));
        Field(entries[1], "q").Should().Be("1");
        Field(entries[1], "k").Should().Be("state");
        Field(entries[1], "m").Should().Be("m1");
        Field(entries[1], "r").Should().Be("1726531200001");
        Field(entries[1], "f").Should().Be(new string('x', 16));
        entries[1]["g"].IsNull.Should().BeTrue();
        Field(entries[2], "s").Should().Be(A.ToString("N"));
        Field(entries[2], "q").Should().Be("2");
        Field(entries[2], "m").Should().Be("m2");
        Field(entries[2], "r").Should().Be("1726531200002");
        Field(entries[2], "g").Should().Be("too-large");
        entries[2]["f"].IsNull.Should().BeTrue();
    }

    [Fact]
    public async Task A_retried_batch_adds_nothing_twice()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);

        var retry = await Store.AppendAsync(Instance, A, [Data(1), Data(2), Data(3)], assignedQ: 3, shareBytes: 8 * MiB);

        retry.Ids.Select(x => x.Q).Should().Equal(3);
        (await EntriesAsync()).Should().HaveCount(4);
    }

    [Fact]
    public async Task A_fully_skipped_retry_still_reports_where_the_session_ended()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var first = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        first.LastId.Should().Be(first.Ids[^1].Id);

        var retry = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);

        retry.Ids.Should().BeEmpty();
        retry.LastId.Should().Be(first.Ids[^1].Id);
        (await Store.ReadCursorAsync(Instance))!.LastId.Should().Be(first.Ids[^1].Id);
    }

    [Fact]
    public async Task An_append_refreshes_the_high_water_time()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var before = (await Store.ReadCursorAsync(Instance))!.HighWaterAt;
        await Task.Delay(20);

        await Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);

        (await Store.ReadCursorAsync(Instance))!.HighWaterAt.Should().BeAfter(before);
    }

    [Fact]
    public async Task A_superseded_session_is_refused_and_told_who_is_current()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.OpenAsync(Instance, B, null, "opt", force: true);

        var result = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);

        result.Status.Should().Be(ObservationWriteStatus.NotCurrent);
        result.CurrentSession.Should().Be(B);
        (await EntriesAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_heartbeat_that_does_not_trim_refreshes_liveness_and_issues_no_memory_usage_or_trim()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var before = (await Store.ReadCursorAsync(Instance))!.HighWaterAt;
        await Task.Delay(20);
        var usage = await CommandCallsAsync("memory|usage");
        var trims = await CommandCallsAsync("xtrim");

        var heartbeat = await Store.HeartbeatAsync(Instance, A, assignedQ: 4, paused: "watermark", shareBytes: 8 * MiB, trim: false);

        heartbeat.Status.Should().Be(ObservationWriteStatus.Ok);
        heartbeat.MeasuredBytes.Should().BeNull("nothing was measured");
        (await CommandCallsAsync("memory|usage")).Should().Be(usage);
        (await CommandCallsAsync("xtrim")).Should().Be(trims);
        var cursor = (await Store.ReadCursorAsync(Instance))!;
        cursor.HighWaterAt.Should().BeAfter(before);
        cursor.HighWaterQ.Should().Be(4);
        cursor.Paused.Should().Be("watermark");
    }

    [Fact]
    public async Task A_heartbeat_that_trims_measures_the_stream()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var usage = await CommandCallsAsync("memory|usage");

        var heartbeat = await Store.HeartbeatAsync(Instance, A, assignedQ: 1, paused: null, shareBytes: 8 * MiB, trim: true);

        heartbeat.MeasuredBytes.Should().BeGreaterThan(0);
        (await CommandCallsAsync("memory|usage")).Should().BeGreaterThan(usage);
    }

    [Fact]
    public async Task A_superseded_or_closed_session_s_heartbeat_without_a_trim_is_refused_and_changes_nothing()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.OpenAsync(Instance, B, null, "opt", force: true);
        var cursor = (await Store.ReadCursorAsync(Instance))!;

        var superseded = await Store.HeartbeatAsync(Instance, A, assignedQ: 9, paused: "oom", shareBytes: 8 * MiB, trim: false);

        superseded.Status.Should().Be(ObservationWriteStatus.NotCurrent);
        superseded.CurrentSession.Should().Be(B);
        (await Store.ReadCursorAsync(Instance)).Should().BeEquivalentTo(cursor, "a refused heartbeat writes nothing");
        await Store.CloseAsync(Instance, B, lastAssignedQ: 0);
        (await Store.HeartbeatAsync(Instance, B, assignedQ: 9, paused: null, shareBytes: 8 * MiB, trim: false)).Status
            .Should().Be(ObservationWriteStatus.Closed);
    }

    [Fact]
    public async Task An_append_to_an_instance_without_a_cursor_is_refused()
    {
        var result = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);

        result.Status.Should().Be(ObservationWriteStatus.NotCurrent);
        result.CurrentSession.Should().BeNull();
    }

    [Fact]
    public async Task The_high_water_mark_follows_assigned_not_appended_sequence_numbers()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);

        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 5, shareBytes: 8 * MiB);

        var cursor = (await Store.ReadCursorAsync(Instance))!;
        cursor.LastQ.Should().Be(1);
        cursor.HighWaterQ.Should().Be(5);
    }

    [Fact]
    public async Task A_heartbeat_never_lowers_the_high_water_mark_and_refreshes_its_time()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 5, shareBytes: 8 * MiB);
        var before = (await Store.ReadCursorAsync(Instance))!.HighWaterAt;
        await Task.Delay(20);

        await Store.HeartbeatAsync(Instance, A, assignedQ: 3, paused: "watermark", shareBytes: 8 * MiB);

        var cursor = (await Store.ReadCursorAsync(Instance))!;
        cursor.HighWaterQ.Should().Be(5);
        cursor.HighWaterAt.Should().BeAfter(before);
        cursor.Paused.Should().Be("watermark");
    }

    [Fact]
    public async Task The_largest_payload_of_a_session_is_recorded_and_reset_by_the_next_open()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1, 100), Data(2, 5000), Data(3, 10)], assignedQ: 3, shareBytes: 8 * MiB);
        (await Store.ReadCursorAsync(Instance))!.MaxEntryBytes.Should().Be(5000);

        await Store.CloseAsync(Instance, A, lastAssignedQ: 3);
        await Store.OpenAsync(Instance, B, null, "opt", force: false);

        (await Store.ReadCursorAsync(Instance))!.MaxEntryBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_waiting_successor_is_reported_to_the_writer_on_append()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.OpenAsync(Instance, B, null, "opt", force: false);

        var result = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);

        result.Pending.Should().BeTrue();
    }

    [Fact]
    public async Task Appends_racing_taints_land_every_sequence_number_exactly_once()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        using var stop = new CancellationTokenSource();
        var taints = Task.Run(async () =>
        {
            var count = 0;
            while (!stop.IsCancellationRequested)
            {
                await Store.TaintAsync(Instance, count % 2 == 0 ? B : C);
                count++;
                await Task.Delay(1);
            }

            return count;
        });

        for (long q = 1; q <= 200; q++)
            (await Store.AppendAsync(Instance, A, [Data(q)], assignedQ: q, shareBytes: 8 * MiB)).Status.Should().Be(ObservationWriteStatus.Ok);
        await stop.CancelAsync();

        (await taints).Should().BePositive();
        (await EntriesAsync()).Where(e => !e["q"].IsNull).Select(e => long.Parse(Field(e, "q")))
            .Should().Equal(Enumerable.Range(1, 200).Select(q => (long)q));
        (await Store.ReadCursorAsync(Instance))!.Tainted.Should().BeOneOf(B.ToString("N"), C.ToString("N"));
    }

    [Fact]
    public async Task A_closed_session_that_is_still_current_can_no_longer_write()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 1);
        var entries = (await EntriesAsync()).Length;

        var append = await Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        var heartbeat = await Store.HeartbeatAsync(Instance, A, assignedQ: 2, paused: "watermark", shareBytes: 8 * MiB);

        append.Status.Should().Be(ObservationWriteStatus.Closed);
        append.CurrentSession.Should().Be(A);
        append.Ids.Should().BeEmpty();
        heartbeat.Status.Should().Be(ObservationWriteStatus.Closed);
        heartbeat.CurrentSession.Should().Be(A);
        (await EntriesAsync()).Should().HaveCount(entries);
        var cursor = (await Store.ReadCursorAsync(Instance))!;
        cursor.LastQ.Should().Be(1);
        cursor.HighWaterQ.Should().Be(1);
        cursor.Paused.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_drop_reason_is_written_under_its_wire_name_without_a_payload()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);

        await Store.AppendAsync(Instance, A,
            [Dropped(1, ObservationDrop.TooLarge), Dropped(2, ObservationDrop.Overflow), Dropped(3, ObservationDrop.Paused)],
            assignedQ: 3, shareBytes: 8 * MiB);

        var drops = (await EntriesAsync()).Skip(1).ToList();
        drops.Select(e => Field(e, "g")).Should().Equal("too-large", "overflow", "paused");
        drops.Should().NotBeEmpty().And.OnlyContain(e => e["f"].IsNull);
    }
}
