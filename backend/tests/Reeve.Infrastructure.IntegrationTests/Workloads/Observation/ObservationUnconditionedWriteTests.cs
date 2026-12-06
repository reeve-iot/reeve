using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationUnconditionedWriteTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    private RedisKey Cur => ObservationKeys.Cur(Instance);

    [Fact]
    public async Task Appends_and_heartbeats_need_no_watch_permission()
    {
        await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var user = $"nowatch-{Guid.NewGuid():N}";
        await Db.ExecuteAsync("ACL", "SETUSER", user, "on", ">pw", "~*", "&*", "+@all", "-watch");
        try
        {
            var config = Configuration();
            config.User = user;
            config.Password = "pw";
            var connection = Owned(await ConnectionMultiplexer.ConnectAsync(config));
            var limited = new RedisObservationStore(connection,
                ObservationTestTelemetry.Metrics(), Microsoft.Extensions.Logging.Abstractions.NullLogger<RedisObservationStore>.Instance);

            ((string?)await connection.GetDatabase().ExecuteAsync("ACL", "WHOAMI")).Should().Be(user);
            await Db.ExecuteAsync("ACL", "LOG", "RESET");
            var append = await limited.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
            var heartbeat = await limited.HeartbeatAsync(Instance, A, assignedQ: 3, paused: "oom", shareBytes: 8 * MiB);

            append.Status.Should().Be(ObservationWriteStatus.Ok);
            append.Ids.Select(i => i.Q).Should().Equal(1, 2);
            heartbeat.Status.Should().Be(ObservationWriteStatus.Ok);
            var cur = await Store.ReadCursorAsync(Instance);
            cur!.LastQ.Should().Be(2);
            cur.HighWaterQ.Should().Be(3);
            cur.Paused.Should().Be("oom");
            ((RedisResult[])(await Db.ExecuteAsync("ACL", "LOG"))!).Should().BeEmpty("no append or heartbeat sends WATCH");
        }
        finally
        {
            await Db.ExecuteAsync("ACL", "DELUSER", user);
        }
    }

    [Fact]
    public async Task A_cursor_that_lost_its_write_permission_closes_the_session_to_writes_and_names_what_is_missing()
    {
        var log = new CapturingLogger();
        var store = new RedisObservationStore(Multiplexer, ObservationTestTelemetry.Metrics(), log);
        await store.OpenAsync(Instance, A, null, "opt", force: false);
        var permissions = (await Db.HashGetAllAsync(Cur)).Where(f => ((string)f.Name!).StartsWith("w:", StringComparison.Ordinal)).ToArray();
        permissions.Should().ContainSingle("an open grants its session one write permission");
        await Db.HashDeleteAsync(Cur, permissions.Select(f => f.Name).ToArray());
        var curBefore = await Db.HashGetAllAsync(Cur);
        var streamBefore = await EntriesAsync();

        var append = await store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        var heartbeat = await store.HeartbeatAsync(Instance, A, assignedQ: 2, paused: null, shareBytes: 8 * MiB);

        append.Status.Should().Be(ObservationWriteStatus.Closed);
        heartbeat.Status.Should().Be(ObservationWriteStatus.Closed);
        (await Db.HashGetAllAsync(Cur)).Should().BeEquivalentTo(curBefore);
        (await EntriesAsync()).Should().HaveCount(streamBefore.Length);
        log.Warnings.Should().Contain(w => w.Contains("w:" + A.ToString("N") + ":", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_permission_removed_after_the_read_is_refused_by_the_server_and_explained_as_closed(bool append)
    {
        var log = new CapturingLogger();
        var store = new RedisObservationStore(Multiplexer, ObservationTestTelemetry.Metrics(), log);
        var open = await store.OpenAsync(Instance, A, null, "opt", force: false);
        var snapshot = await store.ReadSnapshotAsync(Instance);
        await Db.HashDeleteAsync(Cur, $"w:{A:N}:{open.Nonce}");
        var curBefore = await Db.HashGetAllAsync(Cur);

        var status = append
            ? (await store.AppendOnceAsync(snapshot, Instance, A, [Data(1)], assignedQ: 1, open.Nonce!)).Status
            : (await store.HeartbeatOnceAsync(snapshot, Instance, A, assignedQ: 1, paused: null, open.Nonce!)).Status;

        status.Should().Be(ObservationWriteStatus.Closed);
        (await Db.HashGetAllAsync(Cur)).Should().BeEquivalentTo(curBefore);
        log.Warnings.Should().Contain(w => w.Contains("w:" + A.ToString("N") + ":", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stale_append_after_a_forced_open_by_another_session_is_refused_and_writes_nothing()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var stale = await Store.ReadSnapshotAsync(Instance);
        var successor = await Store.OpenAsync(Instance, B, null, "opt", force: true);
        var curBefore = await CurAsync();
        var streamBefore = (await EntriesAsync()).Length;
        var conflicts = Store.Conflicts;

        var result = await Store.AppendOnceAsync(stale, Instance, A, [Data(2), Data(3)], assignedQ: 3, open.Nonce!);

        result.Status.Should().Be(ObservationWriteStatus.NotCurrent);
        result.CurrentSession.Should().Be(B);
        Store.Conflicts.Should().Be(conflicts + 1, "a lost append counts as a lost race, with no retry");
        (await CurAsync()).Should().Equal(curBefore);
        var entries = await EntriesAsync();
        entries.Should().HaveCount(streamBefore);
        entries.SkipWhile(e => StreamId.Parse((string)e.Id!) < successor.OpenId).Skip(1).Should().BeEmpty();
    }

    [Fact]
    public async Task A_stale_append_after_the_sessions_own_close_is_refused_and_writes_nothing()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var stale = await Store.ReadSnapshotAsync(Instance);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 1);
        var curBefore = await CurAsync();
        var streamBefore = (await EntriesAsync()).Length;

        var result = await Store.AppendOnceAsync(stale, Instance, A, [Data(2)], assignedQ: 2, open.Nonce!);

        result.Status.Should().Be(ObservationWriteStatus.Closed);
        (await CurAsync()).Should().Equal(curBefore);
        (await EntriesAsync()).Should().HaveCount(streamBefore);
    }

    [Fact]
    public async Task A_stale_heartbeat_after_a_forced_open_by_another_session_leaves_the_successors_liveness_alone()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var stale = await Store.ReadSnapshotAsync(Instance);
        await Store.OpenAsync(Instance, B, null, "opt", force: true);
        var curBefore = await CurAsync();
        var conflicts = Store.Conflicts;

        var result = await Store.HeartbeatOnceAsync(stale, Instance, A, assignedQ: 9, paused: "oom", open.Nonce!);

        result.Status.Should().Be(ObservationWriteStatus.NotCurrent);
        Store.Conflicts.Should().Be(conflicts + 1);
        (await CurAsync()).Should().Equal(curBefore);
    }

    [Fact]
    public async Task A_stale_heartbeat_after_the_sessions_own_close_writes_nothing()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var stale = await Store.ReadSnapshotAsync(Instance);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);
        var curBefore = await CurAsync();

        var result = await Store.HeartbeatOnceAsync(stale, Instance, A, assignedQ: 9, paused: "oom", open.Nonce!);

        result.Status.Should().Be(ObservationWriteStatus.Closed);
        (await CurAsync()).Should().Equal(curBefore);
    }

    [Theory]
    [InlineData("taint", true)]
    [InlineData("taint", false)]
    [InlineData("reserve", true)]
    [InlineData("reserve", false)]
    [InlineData("wait", true)]
    [InlineData("wait", false)]
    [InlineData("ckptReq", true)]
    [InlineData("ckptReq", false)]
    public async Task A_write_whose_read_predates_a_concurrent_change_to_other_fields_still_commits_and_keeps_that_change(
        string racer, bool append)
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var snapshot = await Store.ReadSnapshotAsync(Instance);
        var (field, expected) = await RaceAsync(racer);
        var conflicts = Store.Conflicts;

        var status = append
            ? (await Store.AppendOnceAsync(snapshot, Instance, A, [Data(1)], assignedQ: 1, open.Nonce!)).Status
            : (await Store.HeartbeatOnceAsync(snapshot, Instance, A, assignedQ: 1, paused: null, open.Nonce!)).Status;

        status.Should().Be(ObservationWriteStatus.Ok);
        Store.Conflicts.Should().Be(conflicts, "nothing was watched, so nothing was retried");
        (await Db.HashGetAsync(Cur, field)).ToString().Should().Be(expected, "the write names none of the racer's fields");
        (await Store.ReadCursorAsync(Instance))!.HighWaterQ.Should().Be(1);
    }

    [Fact]
    public async Task A_wait_recorded_after_the_read_is_reported_by_the_next_write()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var snapshot = await Store.ReadSnapshotAsync(Instance);
        await Store.OpenAsync(Instance, B, null, "opt", force: false);

        var first = await Store.AppendOnceAsync(snapshot, Instance, A, [Data(1)], assignedQ: 1, open.Nonce!);
        var next = await Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB, nonce: open.Nonce!);

        first.Pending.Should().BeFalse();
        next.Pending.Should().BeTrue();
    }

    [Fact]
    public async Task A_cold_write_whose_read_predates_an_append_is_refused()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var snapshot = await Store.ReadSnapshotAsync(Instance);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB, nonce: open.Nonce!);
        var curBefore = await CurAsync();

        var (committed, _) = await Store.OpenOnceAsync(snapshot, Instance, B, null, "opt", force: true, nonce: "b");

        committed.Should().BeFalse("the append rotated rev, which a cold write still checks");
        (await CurAsync()).Should().Equal(curBefore);
    }

    [Fact]
    public async Task A_marker_after_a_stream_set_into_the_future_still_precedes_every_entry_of_a_stale_batch()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB, nonce: open.Nonce!);
        var future = new StreamId(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), 5);
        await Db.ExecuteAsync("XSETID", (string)ObservationKeys.Stream(Instance)!, future.ToString());
        (await Store.RepairAsync(Instance)).Should().BeTrue();
        (await Store.ReadCursorAsync(Instance))!.LastId.Should().Be(future);
        var stale = await Store.ReadSnapshotAsync(Instance);
        var successor = await Store.OpenAsync(Instance, B, null, "opt", force: true);

        await Store.AppendOnceAsync(stale, Instance, A, [Data(2), Data(3)], assignedQ: 3, open.Nonce!);

        successor.OpenId.Should().Be(new StreamId(future.Milliseconds + 1, 0));
        (await EntriesAsync()).Where(e => StreamId.Parse((string)e.Id!) > successor.OpenId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_snapshot_taken_after_the_successors_still_cannot_land_an_entry_after_the_successors_marker()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB, nonce: open.Nonce!);
        await Task.Delay(20);
        var snapshotB = await Store.ReadSnapshotAsync(Instance);
        await Task.Delay(5);
        var snapshotA = await Store.ReadSnapshotAsync(Instance);
        snapshotA.NowMs.Should().BeGreaterThan(snapshotB.NowMs);

        var (committed, successor) = await Store.OpenOnceAsync(snapshotB, Instance, B, null, "opt", force: true, nonce: "b");
        await Store.AppendOnceAsync(snapshotA, Instance, A, [Data(2), Data(3)], assignedQ: 3, open.Nonce!);

        committed.Should().BeTrue();
        (await EntriesAsync()).Where(e => StreamId.Parse((string)e.Id!) > successor.OpenId).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_write_of_the_same_session_after_a_rearm_changes_neither_the_cursor_nor_the_stream(bool appendedBetween)
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB, nonce: open.Nonce!);
        var late = await Store.ReadSnapshotAsync(Instance);
        (await Store.RearmAsync(Instance, A, open.Nonce!, "next")).Should().Be(ObservationWriteStatus.Ok);
        if (appendedBetween)
            (await Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB, nonce: "next")).Status
                .Should().Be(ObservationWriteStatus.Ok);
        var curBefore = await CurAsync();
        var streamBefore = (await EntriesAsync()).Select(e => e.Id.ToString()).ToArray();

        var result = await Store.AppendOnceAsync(late, Instance, A, [Data(2), Data(3)], assignedQ: 3, open.Nonce!);

        result.Status.Should().NotBe(ObservationWriteStatus.Ok);
        (await CurAsync()).Should().Equal(curBefore);
        (await EntriesAsync()).Select(e => e.Id.ToString()).Should().Equal(streamBefore);
        var next = await Store.AppendAsync(Instance, A, [Data(appendedBetween ? 3 : 2)], assignedQ: 3, shareBytes: 8 * MiB, nonce: "next");
        next.Status.Should().Be(ObservationWriteStatus.Ok);
        (await EntriesAsync()).Where(e => !e["q"].IsNull).Select(e => Field(e, "q")).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_rearm_whose_read_predates_a_write_is_refused_once_then_commits_over_that_write_and_repeats_as_a_no_op()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var snapshot = await Store.ReadSnapshotAsync(Instance);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB, nonce: open.Nonce!);

        var (committed, _) = await Store.RearmOnceAsync(snapshot, Instance, A, open.Nonce!, "next");
        (await Store.RearmAsync(Instance, A, open.Nonce!, "next")).Should().Be(ObservationWriteStatus.Ok);
        var armed = await CurAsync();
        (await Store.RearmAsync(Instance, A, open.Nonce!, "next")).Should().Be(ObservationWriteStatus.Ok);

        committed.Should().BeFalse();
        armed.Should().ContainKey($"w:{A:N}:next").And.NotContainKey($"w:{A:N}:{open.Nonce}");
        armed["lastQ"].Should().Be("2");
        StreamId.Parse(armed["lastId"]).Should().BeGreaterThan(StreamId.Parse((string)(await EntriesAsync())[^1].Id!));
        (await CurAsync()).Should().Equal(armed);
    }

    [Fact]
    public async Task A_rearm_never_lowers_the_last_id_of_a_stream_that_is_ahead_of_the_cursor()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB, nonce: open.Nonce!);
        var future = new StreamId(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), 3);
        await Db.ExecuteAsync("XSETID", (string)ObservationKeys.Stream(Instance)!, future.ToString());

        (await Store.RearmAsync(Instance, A, open.Nonce!, "next")).Should().Be(ObservationWriteStatus.Ok);

        (await Store.ReadStreamEndAsync(Instance)).LastId.Should().Be(future, "readers positioned there must not miss what is appended next");
    }

    [Fact]
    public async Task A_rearm_over_a_missing_stream_is_refused_as_corruption_and_changes_nothing()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Db.KeyDeleteAsync(ObservationKeys.Stream(Instance));
        var curBefore = await Db.HashGetAllAsync(Cur);

        var rearm = () => Store.RearmAsync(Instance, A, open.Nonce!, "next");

        (await rearm.Should().ThrowAsync<ObservationStoreCorruptionException>()).Which.Committed.Should().BeFalse();
        (await Db.HashGetAllAsync(Cur)).Should().BeEquivalentTo(curBefore);
    }

    [Fact]
    public async Task A_rearm_of_a_session_that_is_no_longer_current_or_has_closed_says_so()
    {
        var open = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);
        (await Store.RearmAsync(Instance, A, open.Nonce!, "next")).Should().Be(ObservationWriteStatus.Closed);

        await Store.OpenAsync(Instance, B, null, "opt", force: false);

        (await Store.RearmAsync(Instance, A, open.Nonce!, "next")).Should().Be(ObservationWriteStatus.NotCurrent);
    }

    [Fact]
    public async Task A_snapshot_from_before_a_same_session_reopen_cannot_write_after_it()
    {
        var first = await Store.OpenAsync(Instance, A, null, "opt", force: false);
        var stale = await Store.ReadSnapshotAsync(Instance);
        var successor = await Store.OpenAsync(Instance, B, null, "opt", force: true);
        var reopened = await Store.OpenAsync(Instance, A, successor.Generation, "opt", force: true, nonce: "second");
        var curBefore = await CurAsync();
        var streamBefore = (await EntriesAsync()).Length;

        var result = await Store.AppendOnceAsync(stale, Instance, A, [Data(1), Data(2)], assignedQ: 2, first.Nonce!);

        reopened.Nonce.Should().Be("second");
        result.Status.Should().NotBe(ObservationWriteStatus.Ok);
        (await CurAsync()).Should().Equal(curBefore);
        (await EntriesAsync()).Should().HaveCount(streamBefore);
    }

    [Fact]
    public async Task An_open_grants_one_permission_and_a_repeat_of_it_reports_the_one_held_until_the_session_closes()
    {
        var first = await Store.OpenAsync(Instance, A, null, "opt", force: false, nonce: "first");
        var repeat = await Store.OpenAsync(Instance, A, first.Generation, "opt", force: false, nonce: "other");
        var permissions = (await CurAsync()).Keys.Where(k => k.StartsWith("w:", StringComparison.Ordinal)).ToArray();

        await Store.CloseAsync(Instance, A, lastAssignedQ: 0);

        first.Nonce.Should().Be("first");
        repeat.Nonce.Should().Be("first");
        permissions.Should().Equal($"w:{A:N}:first");
        (await CurAsync()).Keys.Should().NotContain(k => k.StartsWith("w:", StringComparison.Ordinal));
    }

    private async Task<Dictionary<string, string>> CurAsync() =>
        (await Db.HashGetAllAsync(Cur)).ToDictionary(e => (string)e.Name!, e => (string)e.Value!);

    private async Task<(string Field, string Expected)> RaceAsync(string racer)
    {
        switch (racer)
        {
            case "taint":
                await Store.TaintAsync(Instance, B);
                return ("tainted", B.ToString("N"));
            case "reserve":
                var generation = await Store.ReserveGenerationAsync(Instance, B);
                return ("g:" + B.ToString("N"), generation.ToString());
            case "wait":
                await Store.OpenAsync(Instance, B, null, "opt", force: false);
                return ("pending", B.ToString("N"));
            default:
                (await Store.RequestCheckpointAsync(Instance, TimeSpan.Zero)).Should().BeTrue();
                return ("ckptReq", (await Db.HashGetAsync(Cur, "ckptReq")).ToString());
        }
    }

    private sealed class CapturingLogger : ILogger<RedisObservationStore>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) lock (Warnings) Warnings.Add(formatter(state, exception));
        }
    }
}
