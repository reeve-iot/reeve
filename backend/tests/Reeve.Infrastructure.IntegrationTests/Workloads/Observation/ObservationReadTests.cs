using System.Text;
using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationReadTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    private const string Tricky = "{\"n\":\"za\\u017c\\u00f3\\u0142\\u0107 \\\"g\\u0119\\u015bl\\u0105\\\"\",\"e\":\"\\\\\\n\"}";

    [Fact]
    public async Task A_data_entry_round_trips_every_field_it_was_appended_with()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        var payload = Encoding.UTF8.GetBytes(Tricky);
        await Store.AppendAsync(Instance, A, [new ObservationEntry(1, "state", "msg-1", 1_726_531_200_123, ObservationDrop.None, payload)],
            assignedQ: 1, shareBytes: 8 * MiB);

        var entries = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100);

        var data = entries.Single(e => e.Kind == ObservationEntryKind.Data);
        data.Session.Should().Be(A);
        data.Q.Should().Be(1);
        data.FrameKind.Should().Be("state");
        data.MessageId.Should().Be("msg-1");
        data.ReceivedAtMs.Should().Be(1_726_531_200_123);
        data.Drop.Should().Be(ObservationDrop.None);
        data.Undecodable.Should().BeFalse();
        data.PayloadJson.Should().Be(Tricky);
        data.Marker.Should().BeNull();
        Encoding.UTF8.GetBytes(data.PayloadJson!).Should().Equal(payload);
    }

    [Fact]
    public async Task A_batched_read_answers_every_instance_exactly_what_a_read_of_its_own_would()
    {
        var second = Guid.NewGuid();
        var unopened = Guid.NewGuid();
        try
        {
            await Store.OpenAsync(Instance, A, null, "h1", force: false);
            await Store.AppendAsync(Instance, A, [Data(1), Data(2), Data(3)], assignedQ: 3, shareBytes: 8 * MiB);
            var open = await Store.OpenAsync(second, B, null, "h2", force: false);
            await Store.AppendAsync(second, B, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);

            var capped = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 2);
            var afterOpen = await Store.ReadEntriesAsync(second, open.OpenId, 100);
            var nothing = await Store.ReadEntriesAsync(unopened, StreamId.Zero, 100);

            var batched = await Store.ReadEntriesAsync(
            [
                new ObservationReadRequest(Instance, StreamId.Zero, 2),
                new ObservationReadRequest(second, open.OpenId, 100),
                new ObservationReadRequest(unopened, StreamId.Zero, 100),
            ]);

            batched.Keys.Should().BeEquivalentTo(new[] { Instance, second, unopened });
            batched.Values.Should().NotBeEmpty().And.OnlyContain(read => read.Failure == null);
            batched[Instance].Entries.Should().Equal(capped);
            batched[Instance].Entries.Should().HaveCount(2, "a request's count bounds its own reply");
            batched[second].Entries.Should().Equal(afterOpen);
            batched[second].Entries.Select(e => e.Q).Should().Equal(1, 2);
            batched[unopened].Entries.Should().Equal(nothing).And.BeEmpty();
        }
        finally
        {
            await Db.KeyDeleteAsync(ObservationKeys.All(second));
            await Db.KeyDeleteAsync(ObservationKeys.All(unopened));
            await Db.SetRemoveAsync(ObservationKeys.Instances, [second.ToString("N"), unopened.ToString("N")]);
        }
    }

    [Fact]
    public async Task A_batched_read_of_a_key_that_is_not_a_stream_costs_that_instance_and_no_other()
    {
        var broken = Guid.NewGuid();
        try
        {
            await Store.OpenAsync(Instance, A, null, "h1", force: false);
            await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
            await Db.StringSetAsync(ObservationKeys.Stream(broken), "not a stream");

            var batched = await Store.ReadEntriesAsync(
            [
                new ObservationReadRequest(broken, StreamId.Zero, 100),
                new ObservationReadRequest(Instance, StreamId.Zero, 100),
            ]);

            batched[broken].Failure.Should().NotBeNull();
            batched[broken].Entries.Should().BeEmpty();
            batched[Instance].Failure.Should().BeNull();
            batched[Instance].Entries.Should().NotBeEmpty("one instance's bad key is not the round's failure");
        }
        finally
        {
            await Db.KeyDeleteAsync(ObservationKeys.All(broken));
            await Db.SetRemoveAsync(ObservationKeys.Instances, broken.ToString("N"));
        }
    }

    [Fact]
    public async Task Entries_carry_the_stream_id_they_were_written_under()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);

        var entries = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100);

        entries.Where(e => e.Kind == ObservationEntryKind.Data).Select(e => e.Id).Should().Equal(append.Ids.Select(i => i.Id));
    }

    [Fact]
    public async Task An_open_marker_decodes_its_chain_fields()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 2);
        await Store.OpenAsync(Instance, B, null, "h2", force: false);

        var entries = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100);

        var opens = entries.Where(e => e.Kind == ObservationEntryKind.Open).ToList();
        opens.Should().HaveCount(2);
        opens[0].Session.Should().Be(A);
        opens[0].Marker!.Prior.Should().Be(Guid.Empty);
        opens[0].Marker!.PriorLastQ.Should().Be(0);
        opens[0].Marker!.PriorClosed.Should().BeTrue();
        opens[0].Marker!.Opt.Should().Be("h1");
        opens[1].Session.Should().Be(B);
        opens[1].Marker!.Prior.Should().Be(A);
        opens[1].Marker!.PriorLastQ.Should().Be(2);
        opens[1].Marker!.PriorClosed.Should().BeTrue();
        opens[1].Marker!.Opt.Should().Be("h2");
    }

    [Fact]
    public async Task An_open_over_a_live_session_decodes_its_predecessor_as_unclean()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.OpenAsync(Instance, B, null, "h1", force: true);

        var entries = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100);

        var second = entries.Last(e => e.Kind == ObservationEntryKind.Open);
        second.Marker!.Prior.Should().Be(A);
        second.Marker!.PriorLastQ.Should().Be(1);
        second.Marker!.PriorClosed.Should().BeFalse();
    }

    [Fact]
    public async Task A_close_marker_decodes_the_last_q_the_session_assigned()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 7);

        var entries = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100);

        var close = entries.Single(e => e.Kind == ObservationEntryKind.Close);
        close.Session.Should().Be(A);
        close.Marker!.Last.Should().Be(7);
        close.PayloadJson.Should().BeNull();
    }

    [Theory]
    [InlineData(ObservationDrop.TooLarge)]
    [InlineData(ObservationDrop.Overflow)]
    [InlineData(ObservationDrop.Paused)]
    public async Task A_drop_marker_decodes_as_a_data_entry_carrying_its_reason(ObservationDrop reason)
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        await Store.AppendAsync(Instance, A, [Dropped(4, reason)], assignedQ: 4, shareBytes: 8 * MiB);

        var entries = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100);

        var drop = entries.Single(e => e.Kind == ObservationEntryKind.Data);
        drop.Q.Should().Be(4);
        drop.Drop.Should().Be(reason);
        drop.PayloadJson.Should().BeNull();
        drop.Marker.Should().BeNull();
    }

    [Fact]
    public async Task Reading_starts_after_the_given_id()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2), Data(3)], assignedQ: 3, shareBytes: 8 * MiB);

        var entries = await Store.ReadEntriesAsync(Instance, append.Ids[0].Id, 100);

        entries.Select(e => e.Q).Should().Equal(2, 3);
    }

    [Fact]
    public async Task Count_caps_the_reply()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2), Data(3)], assignedQ: 3, shareBytes: 8 * MiB);

        var entries = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 2);

        entries.Should().HaveCount(2);
        entries[0].Kind.Should().Be(ObservationEntryKind.Open);
        entries[1].Q.Should().Be(1);
    }

    [Fact]
    public async Task An_entry_with_an_unknown_marker_kind_decodes_as_data_this_host_cannot_read()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        var id = await Db.StreamAddAsync(ObservationKeys.Stream(Instance),
            [new NameValueEntry("s", A.ToString("N")), new NameValueEntry("q", 5), new NameValueEntry("g", "from-a-newer-host")]);

        var entries = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100);

        var unknown = entries[^1];
        unknown.Id.Should().Be(StreamId.Parse(id.ToString()!));
        unknown.Kind.Should().Be(ObservationEntryKind.Data);
        unknown.Undecodable.Should().BeTrue();
        unknown.Drop.Should().Be(ObservationDrop.None);
        unknown.Session.Should().Be(A);
        unknown.Q.Should().Be(5);
        unknown.PayloadJson.Should().BeNull();
    }

    [Fact]
    public async Task An_entry_missing_its_fields_decodes_as_data_this_host_cannot_read()
    {
        var id = await Db.StreamAddAsync(ObservationKeys.Stream(Instance), [new NameValueEntry("nonsense", "1")]);

        var entries = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100);

        entries.Should().ContainSingle();
        entries[0].Id.Should().Be(StreamId.Parse(id.ToString()!));
        entries[0].Kind.Should().Be(ObservationEntryKind.Data);
        entries[0].Undecodable.Should().BeTrue();
        entries[0].Session.Should().Be(Guid.Empty);
        entries[0].Q.Should().Be(0);
        entries[0].FrameKind.Should().BeEmpty();
        entries[0].MessageId.Should().BeEmpty();
    }

    [Fact]
    public async Task An_open_marker_without_a_readable_session_decodes_as_data_this_host_cannot_read()
    {
        await Db.StreamAddAsync(ObservationKeys.Stream(Instance),
            [new NameValueEntry("g", "open"), new NameValueEntry("s", "not-a-guid"), new NameValueEntry("opt", "h1")]);

        var entries = await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100);

        entries.Should().ContainSingle();
        entries[0].Kind.Should().Be(ObservationEntryKind.Data);
        entries[0].Undecodable.Should().BeTrue();
        entries[0].Marker.Should().BeNull();
    }

    [Fact]
    public async Task A_missing_stream_reads_as_empty()
    {
        (await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100)).Should().BeEmpty();
    }

    [Fact]
    public async Task Reads_leave_the_cursor_untouched()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var before = await Db.HashGetAllAsync(ObservationKeys.Cur(Instance));

        await Store.ReadEntriesAsync(Instance, StreamId.Zero, 100);
        await Store.ReadCursorsAsync([Instance]);
        await Store.ReadStreamEndAsync(Instance);

        var after = await Db.HashGetAllAsync(ObservationKeys.Cur(Instance));
        after.Select(e => $"{e.Name}={e.Value}").Should().BeEquivalentTo(before.Select(e => $"{e.Name}={e.Value}"));
    }

    [Fact]
    public async Task Cursors_are_read_for_several_instances_with_the_redis_clock()
    {
        var other = Guid.NewGuid();
        try
        {
            await Store.OpenAsync(Instance, A, null, "h1", force: false);
            await Store.AppendAsync(Instance, A, [Data(1, payloadBytes: 300)], assignedQ: 1, shareBytes: 8 * MiB);
            await Store.OpenAsync(other, B, null, "h2", force: false);

            var batch = await Store.ReadCursorsAsync([Instance, other, Guid.NewGuid()]);

            batch.Cursors.Should().HaveCount(3);
            batch.Cursors[Instance]!.SessionId.Should().Be(A);
            batch.Cursors[Instance]!.LastQ.Should().Be(1);
            batch.Cursors[Instance]!.MaxEntryBytes.Should().Be(300);
            batch.Cursors[Instance]!.Opt.Should().Be("h1");
            batch.Cursors[other]!.SessionId.Should().Be(B);
            batch.RedisTime.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
        }
        finally
        {
            await Db.KeyDeleteAsync(ObservationKeys.All(other));
            await Db.SetRemoveAsync(ObservationKeys.Instances, other.ToString("N"));
        }
    }

    [Fact]
    public async Task A_cursor_batch_agrees_with_the_single_cursor_read()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);

        var batch = await Store.ReadCursorsAsync([Instance]);

        batch.Cursors[Instance].Should().Be(await Store.ReadCursorAsync(Instance));
    }

    [Fact]
    public async Task An_instance_holding_only_a_reservation_reads_as_no_cursor()
    {
        await Store.ReserveGenerationAsync(Instance, A);

        var batch = await Store.ReadCursorsAsync([Instance]);

        batch.Cursors[Instance].Should().BeNull();
    }

    [Fact]
    public async Task An_empty_instance_list_still_reads_the_redis_clock()
    {
        var batch = await Store.ReadCursorsAsync([]);

        batch.Cursors.Should().BeEmpty();
        batch.RedisTime.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_stream_end_of_a_missing_stream_is_zero()
    {
        (await Store.ReadStreamEndAsync(Instance)).Should().Be((StreamId.Zero, 0L));
    }

    [Fact]
    public async Task The_stream_end_is_the_last_generated_id_and_the_length()
    {
        await Store.OpenAsync(Instance, A, null, "h1", force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);

        var (lastId, length) = await Store.ReadStreamEndAsync(Instance);

        lastId.Should().Be(append.Ids[^1].Id);
        length.Should().Be(3);
    }
}
