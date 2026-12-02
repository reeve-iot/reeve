using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationSessionWriterTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private const string SupersededReason = "superseded by a newer session";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private static readonly Guid P = Guid.NewGuid();
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private readonly string _connectionString = redis.ConnectionString;

    [Fact]
    public async Task Opens_appends_in_order_heartbeats_and_closes_with_the_assigned_q()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        h.Assign(kind: "alpha", bytes: 10);
        h.Assign(kind: "beta", bytes: 20);
        h.Assign(kind: "gamma", bytes: 30);
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 3, "three observations appended");

        var data = await DataEntriesAsync();
        data.Select(e => Field(e, "q")).Should().Equal("1", "2", "3");
        data.Select(e => Field(e, "k")).Should().Equal("alpha", "beta", "gamma");
        data.Select(e => Field(e, "m")).Should().Equal("m1", "m2", "m3");
        data.Select(e => ((byte[])e["f"]!).Length).Should().Equal(10, 20, 30);
        data.Select(e => Field(e, "r")).Should().Equal(ReceivedAt(1).ToString(), ReceivedAt(2).ToString(), ReceivedAt(3).ToString());
        (await Db.SetContainsAsync(ObservationKeys.Instances, Instance.ToString("N"))).Should().BeTrue();

        var hwAt = (long)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "hwAt");
        await EventuallyAsync(async () => (long)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "hwAt") > hwAt,
            "a heartbeat without traffic advances hwAt");

        await h.Writer.CloseAsync(CancellationToken.None);

        var close = (await EntriesAsync())[^1];
        Field(close, "g").Should().Be("close");
        Field(close, "last").Should().Be("3");
        h.Writer.State.Should().Be(ObservationWriterState.Closed);
    }

    [Fact]
    public async Task A_frame_whose_dispatch_has_not_returned_is_not_appended()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        h.Assign(applied: false);

        await EventuallyAsync(async () => (await CurAsync())["hwQ"] == "1", "the owner's cursor shows it took the frame in");
        var hwAt = (long)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "hwAt");
        await EventuallyAsync(async () => (long)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "hwAt") > hwAt,
            "a heartbeat, so the pump has had its chance");
        (await DataEntriesAsync()).Should().BeEmpty("the stream must not run ahead of the plugin");
    }

    [Fact]
    public async Task A_frame_is_appended_once_its_dispatch_returns()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        var q = h.Assign(applied: false);
        await EventuallyAsync(async () => (await CurAsync())["hwQ"] == "1", "the owner's cursor shows it took the frame in");

        h.Writer.Completed(q);

        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the observation appended");
        Field((await DataEntriesAsync())[0], "q").Should().Be("1");
    }

    [Fact]
    public async Task A_frame_a_dispatch_lost_still_reaches_the_stream()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        var lost = h.Assign(applied: false);
        h.Writer.Dropped(lost);
        h.Writer.Completed(lost);

        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the lost observation appended anyway");
        ((byte[])(await DataEntriesAsync())[0]["f"]!).Should().NotBeEmpty("its payload is what a recovery delivers");
        h.Writer.CheckpointPosition().Q.Should().Be(0, "though no checkpoint of this session claims it");
    }

    [Fact]
    public async Task Closing_publishes_what_a_session_left_unresolved()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        var unresolved = h.Assign(applied: false);
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the applied observation appended");

        await h.Writer.CloseAsync(CancellationToken.None);

        (await DataEntriesAsync()).Select(e => Field(e, "q")).Should().Equal("1", "2");
        unresolved.Should().Be(2);
    }

    [Fact]
    public async Task Appended_entries_are_counted_by_kind_and_the_trim_after_them_is_reported()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        h.Assign(kind: "alpha", bytes: 10);
        h.Assign(kind: "beta", bytes: 20);
        h.Assign(kind: "beta", bytes: 30);
        await EventuallyAsync(() => Task.FromResult(h.Probe.Total(ObservationMetrics.AppendedTotal) >= 3), "three appends counted");

        var appended = h.Probe.Seen(ObservationMetrics.AppendedTotal);
        appended.Should().NotBeEmpty().And.OnlyContain(m => m.Tag("workload") == ObservationTestTelemetry.Workload);
        appended.Where(m => m.Tag("kind") == "alpha").Sum(m => m.Value).Should().Be(1);
        appended.Where(m => m.Tag("kind") == "beta").Sum(m => m.Value).Should().Be(2);

        h.Probe.Collect();
        var bytes = h.Probe.Latest(ObservationMetrics.BytesGauge).Should().ContainSingle().Subject;
        bytes.Tag("workload").Should().Be(ObservationTestTelemetry.Workload);
        bytes.Value.Should().BeGreaterThan(0, "the trim after the append measured what the stream now holds");
        var share = ObservationBudget.Share(Fast(), ObservationBudget.Total(Fast(), replicas: 1), 1);
        h.Probe.Latest(ObservationMetrics.ShareBytesGauge).Should().ContainSingle().Which.Value.Should().Be(share);
        h.Probe.TagValues().Should().NotBeEmpty().And.OnlyContain(value => !IsInstanceId(value));

        await h.Writer.CloseAsync(CancellationToken.None);
        h.Probe.Collect(fresh: true);
        h.Probe.Latest(ObservationMetrics.BytesGauge).Should().BeEmpty("a writer that ended stops reporting its stream");
    }

    [Fact]
    public async Task The_instance_is_registered_again_every_interval()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        await EventuallyAsync(() => Db.SetContainsAsync(ObservationKeys.Instances, Instance.ToString("N")), "registered");

        await Db.SetRemoveAsync(ObservationKeys.Instances, Instance.ToString("N"));

        await EventuallyAsync(() => Db.SetContainsAsync(ObservationKeys.Instances, Instance.ToString("N")), "registered again");
    }

    [Fact]
    public async Task Waits_behind_a_live_predecessor_and_opens_after_it_closes()
    {
        var other = await OtherReplicaStoreAsync();
        await other.OpenAsync(Instance, P, null, "opt", force: false);
        await using var h = Build(A, Fast(graceMs: 60_000));
        h.Start();

        await EventuallyAsync(async () => (string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "pending") == A.ToString("N"),
            "the writer waits as pending");
        h.Writer.State.Should().Be(ObservationWriterState.Opening);
        await other.CloseAsync(Instance, P, lastAssignedQ: 0);

        await h.WaitForAsync(ObservationWriterState.Open);
        var open = (await EntriesAsync()).Last(e => Field(e, "g") == "open");
        Field(open, "s").Should().Be(A.ToString("N"));
        Field(open, "prior").Should().Be(P.ToString("N"));
        Field(open, "priorClosed").Should().Be("1");
    }

    [Fact]
    public async Task Forces_the_open_once_the_grace_has_passed()
    {
        var other = await OtherReplicaStoreAsync();
        await other.OpenAsync(Instance, P, null, "opt", force: false);
        await using var h = Build(A, Fast(graceMs: 300));
        h.Start();

        await h.WaitForAsync(ObservationWriterState.Open);

        var open = (await EntriesAsync()).Last(e => Field(e, "g") == "open");
        Field(open, "s").Should().Be(A.ToString("N"));
        Field(open, "prior").Should().Be(P.ToString("N"));
        Field(open, "priorClosed").Should().Be("0");
    }

    [Fact]
    public async Task The_grace_is_measured_from_the_registration_not_from_building_the_writer()
    {
        var other = await OtherReplicaStoreAsync();
        await other.OpenAsync(Instance, P, null, "opt", force: false);
        var registeredAt = TimeProvider.System.GetTimestamp() - 61 * TimeProvider.System.TimestampFrequency;
        await using var h = Build(A, Fast(graceMs: 60_000), registeredAt: registeredAt);
        h.Start();

        await h.WaitForAsync(ObservationWriterState.Open);

        var open = (await EntriesAsync()).Last(e => Field(e, "g") == "open");
        Field(open, "s").Should().Be(A.ToString("N"));
        Field(open, "priorClosed").Should().Be("0");
    }

    [Fact]
    public async Task An_older_registration_is_superseded_without_writing_anything()
    {
        var other = await OtherReplicaStoreAsync();
        await other.OpenAsync(Instance, P, null, "opt", force: false);
        (await other.OpenAsync(Instance, A, null, "opt", force: false)).Status.Should().Be(ObservationOpenStatus.Wait);
        (await other.OpenAsync(Instance, B, null, "opt", force: false)).Status.Should().Be(ObservationOpenStatus.Wait);
        await using var h = Build(A);
        h.Assign();
        h.Assign();

        h.Start();
        await h.Run.WaitAsync(Deadline);

        h.Writer.State.Should().Be(ObservationWriterState.Superseded);
        await EventuallyAsync(() => Task.FromResult(!h.CloseReasons.IsEmpty), "the connection was asked to close");
        h.CloseReasons.Should().Equal(SupersededReason);
        h.Writer.Queue.Count.Should().Be(0);
        h.Budget.UsedBytes.Should().Be(0);
        h.Assign().Should().Be(3, "later observations still consume their q");
        h.Writer.Queue.Count.Should().Be(0);
        h.Budget.UsedBytes.Should().Be(0);

        await h.Writer.CloseAsync(CancellationToken.None);
        h.Writer.State.Should().Be(ObservationWriterState.Superseded);
        (await EntriesAsync()).Where(e => Field(e, "s") == A.ToString("N")).Should().BeEmpty();
        SupersededPaths(h).Should().Equal(ObservationSessionWriter.RegistrationPath);
    }

    [Fact]
    public async Task A_registration_that_moved_on_never_marks_the_live_session_pending_even_with_a_higher_generation()
    {
        await using var live = Build(B);
        live.Start();
        await live.WaitForAsync(ObservationWriterState.Open);
        var other = await OtherReplicaStoreAsync();
        var slowReservation = await other.ReserveGenerationAsync(Instance, A);
        await using var stale = Build(A, Fast(graceMs: 60_000), store: other, generation: slowReservation);
        stale.Registered = false;

        stale.Start();
        await stale.Run.WaitAsync(Deadline);

        stale.Writer.State.Should().Be(ObservationWriterState.Superseded);
        await EventuallyAsync(() => Task.FromResult(!stale.CloseReasons.IsEmpty), "the stale connection was asked to close");
        var heartbeats = live.Writer.Heartbeats;
        await EventuallyAsync(() => Task.FromResult(live.Writer.Heartbeats >= heartbeats + 3), "the live session heartbeats on");
        (await Store.ReadCursorAsync(Instance))!.Pending.Should().BeEmpty();
        live.Writer.State.Should().Be(ObservationWriterState.Open);
        live.CloseReasons.Should().BeEmpty();
        (await EntriesAsync()).Should().NotContain(e => Field(e, "s") == A.ToString("N"));
    }

    [Fact]
    public async Task Without_a_reserved_generation_a_registration_landing_during_the_check_is_never_outranked()
    {
        var other = await OtherReplicaStoreAsync();
        long? successorGeneration = null;
        await using var stale = Build(A, Fast(graceMs: 60_000), generation: null);
        stale.OnRegisteredCheck = async () =>
        {
            if (successorGeneration is not null) return false;
            successorGeneration = await other.ReserveGenerationAsync(Instance, B);
            return true;
        };

        stale.Start();
        await stale.WaitForAsync(ObservationWriterState.Open);

        var opened = (await Store.ReadCursorAsync(Instance))!;
        opened.SessionId.Should().Be(A);
        opened.Generation.Should().BeLessThan(successorGeneration!.Value, "the stale registration reserved before the check");
        await using var successor = Build(B, Fast(graceMs: 60_000), store: other, generation: successorGeneration);
        successor.Start();
        await stale.Run.WaitAsync(Deadline);
        stale.Writer.State.Should().Be(ObservationWriterState.Superseding);
        await stale.Writer.CloseAsync(CancellationToken.None);
        await successor.WaitForAsync(ObservationWriterState.Open);
        successor.Writer.HasBeenIn(ObservationWriterState.Superseded).Should().BeFalse();
        (await Store.ReadCursorAsync(Instance))!.SessionId.Should().Be(B);
    }

    [Fact]
    public async Task A_close_that_cancels_an_open_in_flight_withdraws_the_pending_it_may_have_recorded()
    {
        using var admin = await AdminAsync();
        var adminDb = admin.GetDatabase();
        var other = await OtherReplicaStoreAsync();
        await other.OpenAsync(Instance, P, null, "opt", force: false);
        await using var h = Build(A, Fast(graceMs: 60_000));
        var paused = 0;
        h.OnRegisteredCheck = async () =>
        {
            if (Interlocked.Exchange(ref paused, 1) == 0) await adminDb.ExecuteAsync("CLIENT", "PAUSE", "20000", "WRITE");
            return true;
        };
        try
        {
            h.Start();
            await EventuallyAsync(async () => await BlockedClientsAsync(adminDb) > 0, "the open's transaction is held by the pause");

            var closing = h.Writer.CloseAsync(CancellationToken.None);
            await h.Run.WaitAsync(Deadline);
            await adminDb.ExecuteAsync("CLIENT", "UNPAUSE");
            await closing.WaitAsync(Deadline);
        }
        finally
        {
            await adminDb.ExecuteAsync("CLIENT", "UNPAUSE");
        }

        h.Writer.HasBeenIn(ObservationWriterState.Open).Should().BeFalse();
        (await Store.ReadCursorAsync(Instance))!.Pending.Should().BeEmpty("the open committed pending after the close cancelled it");
        (await other.HeartbeatAsync(Instance, P, assignedQ: 0, paused: null, shareBytes: 8 * MiB)).Pending.Should().BeFalse();
    }

    [Fact]
    public async Task A_waiter_whose_registration_moves_on_withdraws_its_pending_and_stops()
    {
        var other = await OtherReplicaStoreAsync();
        await other.OpenAsync(Instance, P, null, "opt", force: false);
        await using var h = Build(A, Fast(graceMs: 60_000));
        h.Start();
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))!.Pending == A.ToString("N"), "the writer waits as pending");

        h.Registered = false;
        await h.Run.WaitAsync(Deadline);

        h.Writer.State.Should().Be(ObservationWriterState.Superseded);
        var cursor = (await Store.ReadCursorAsync(Instance))!;
        cursor.Pending.Should().BeEmpty();
        cursor.PendingGeneration.Should().BeNull();
        (await other.HeartbeatAsync(Instance, P, assignedQ: 0, paused: null, shareBytes: 8 * MiB)).Pending.Should().BeFalse();
        await EventuallyAsync(() => Task.FromResult(!h.CloseReasons.IsEmpty), "the connection was asked to close");
    }

    [Fact]
    public async Task Closing_a_waiter_that_never_opened_withdraws_its_pending()
    {
        var other = await OtherReplicaStoreAsync();
        await other.OpenAsync(Instance, P, null, "opt", force: false);
        await using var h = Build(A, Fast(graceMs: 60_000));
        h.Start();
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))!.Pending == A.ToString("N"), "the writer waits as pending");

        await h.RunCts.CancelAsync();
        await h.Run.WaitAsync(Deadline);
        await h.Writer.CloseAsync(CancellationToken.None);

        (await Store.ReadCursorAsync(Instance))!.Pending.Should().BeEmpty();
        (await other.HeartbeatAsync(Instance, P, assignedQ: 0, paused: null, shareBytes: 8 * MiB)).Pending.Should().BeFalse();
        (await EntriesAsync()).Should().NotContain(e => Field(e, "s") == A.ToString("N"));
    }

    [Fact]
    public async Task Appends_under_continuous_traffic_stand_in_for_heartbeats_and_heartbeats_resume_when_it_stops()
    {
        var clock = new SteppedClock();
        await using var h = Build(A, Fast(heartbeatMs: 1_000), time: clock);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        for (var i = 1; i <= 10; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(600));
            h.Assign();
            await EventuallyAsync(async () => (await DataEntriesAsync()).Length == i, $"observation {i} appended");
        }

        h.Writer.Heartbeats.Should().Be(0, "every append refreshed hwQ and hwAt within the interval, over six intervals");
        (await Store.ReadCursorAsync(Instance))!.HighWaterQ.Should().Be(10);
        clock.Advance(TimeSpan.FromMilliseconds(1_500));
        await EventuallyAsync(() => Task.FromResult(h.Writer.Heartbeats > 0), "a heartbeat once traffic stopped");
    }

    [Fact]
    public async Task An_idle_session_trims_on_its_first_heartbeat_only_and_refreshes_liveness_on_every_one()
    {
        var clock = new CountingClock();
        await using var h = Build(A, Fast(heartbeatMs: 1_000), time: clock);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        await EventuallyAsync(() => Task.FromResult(clock.Timers >= 1), "the pump waits for its first heartbeat");
        var usage = await CommandCallsAsync("memory|usage");
        var trims = await CommandCallsAsync("xtrim");

        await StepHeartbeatAsync(h, clock, 1);
        (await CommandCallsAsync("memory|usage")).Should().BeGreaterThan(usage, "a new session trims on its first heartbeat");
        usage = await CommandCallsAsync("memory|usage");

        for (var n = 2; n <= 7; n++) await StepHeartbeatAsync(h, clock, n);

        (await CommandCallsAsync("memory|usage")).Should().Be(usage, "an idle heartbeat measures nothing");
        (await CommandCallsAsync("xtrim")).Should().Be(trims, "an idle heartbeat trims nothing");
    }

    [Fact]
    public async Task Heartbeats_after_an_append_do_not_trim_and_the_gauge_keeps_what_the_append_measured()
    {
        var clock = new SteppedClock();
        await using var h = Build(A, Fast(heartbeatMs: 1_000), time: clock);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign(bytes: 200);
        double measured = 0;
        await EventuallyAsync(() =>
        {
            h.Probe.Collect(fresh: true);
            var gauge = h.Probe.Latest(ObservationMetrics.BytesGauge);
            if (gauge.Count == 1) measured = gauge[0].Value;
            return Task.FromResult(gauge.Count == 1);
        }, "the append measured its stream");
        measured.Should().BeGreaterThan(0);
        var usage = await CommandCallsAsync("memory|usage");
        var trims = await CommandCallsAsync("xtrim");

        for (var n = 1; n <= 2; n++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1_500));
            await EventuallyAsync(() => Task.FromResult(h.Writer.Heartbeats >= n), $"heartbeat {n} after the append");
        }

        (await CommandCallsAsync("memory|usage")).Should().Be(usage, "a heartbeat after a trimming append measures nothing");
        (await CommandCallsAsync("xtrim")).Should().Be(trims, "a heartbeat after a trimming append trims nothing");
        h.Probe.Collect(fresh: true);
        h.Probe.Latest(ObservationMetrics.BytesGauge).Should().ContainSingle().Which.Value.Should().Be(measured,
            "a heartbeat that did not trim leaves the gauge on the last measurement, not at zero");
    }

    [Fact]
    public async Task A_heartbeat_after_an_append_that_failed_trims_because_the_append_may_have_written()
    {
        using var admin = await AdminAsync();
        var adminDb = admin.GetDatabase();
        var user = $"obs-writer-{Guid.NewGuid():N}";
        await adminDb.ExecuteAsync("ACL", "SETUSER", user, "on", ">pw", "~*", "&*", "+@all");
        try
        {
            using var restricted = await ConnectAsAsync(user);
            var clock = new CountingClock();
            await using var h = Build(A, Fast(heartbeatMs: 1_000), time: clock,
                store: new RedisObservationStore(restricted, ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance));
            h.Start();
            await h.WaitForAsync(ObservationWriterState.Open);
            await EventuallyAsync(() => Task.FromResult(clock.Timers >= 1), "the pump waits for its first heartbeat");
            for (var n = 1; n <= 2; n++)
            {
                var timers = clock.Timers;
                clock.Advance(TimeSpan.FromMilliseconds(1_500));
                await EventuallyAsync(() => Task.FromResult(h.Writer.Heartbeats >= n && clock.Timers > timers),
                    $"idle heartbeat {n} and the pump waiting again");
            }

            await adminDb.ExecuteAsync("ACL", "SETUSER", user, "-xadd");
            await adminDb.ExecuteAsync("ACL", "LOG", "RESET");
            var batchTimers = clock.Timers;
            h.Assign(bytes: 64);
            await EventuallyAsync(() => Task.FromResult(clock.Timers > batchTimers), "the pump waits out the batch interval");
            clock.Advance(TimeSpan.FromMilliseconds(10));
            await EventuallyAsync(async () => await DeniedAsync(adminDb, user, "xadd") >= 1, "the append was refused");
            h.Writer.HasBeenIn(ObservationWriterState.Paused).Should().BeFalse();
            var usage = await CommandCallsAsync("memory|usage");

            clock.Advance(TimeSpan.FromMilliseconds(1_500));

            await EventuallyAsync(async () => await CommandCallsAsync("memory|usage") > usage,
                "the heartbeat after the failed append trimmed and measured");
            (await DataEntriesAsync()).Should().BeEmpty("the append never succeeded, so the trim came from the heartbeat");
        }
        finally
        {
            await adminDb.ExecuteAsync("ACL", "DELUSER", user);
        }
    }

    [Fact]
    public async Task A_superseded_owner_s_append_is_still_refused()
    {
        await using var h = Build(A, Fast(graceMs: 60_000, heartbeatMs: 60_000));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Registered = false;

        await Store.OpenAsync(Instance, B, null, "opt", force: true);
        h.Assign();
        await h.Run.WaitAsync(Deadline);

        h.Writer.State.Should().Be(ObservationWriterState.Superseded);
        h.Writer.Heartbeats.Should().Be(0, "only the append met the newer session");
        (await DataEntriesAsync()).Should().BeEmpty("a superseded owner adds nothing");
        (await CurAsync())["s"].Should().Be(B.ToString("N"));
    }

    [Fact]
    public async Task A_heartbeat_due_in_under_a_millisecond_suspends_the_pump_instead_of_spinning()
    {
        var clock = new CountingClock();
        var counting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = Build(A, Fast(heartbeatMs: 1_000), time: clock, countInstances: async ct =>
        {
            counting.TrySetResult();
            await release.Task.WaitAsync(ct);
            return 1;
        });
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        await EventuallyAsync(() => Task.FromResult(clock.Timers == 1), "the pump waits for its first heartbeat");

        clock.Advance(TimeSpan.FromSeconds(1));
        await counting.Task.WaitAsync(Deadline);
        clock.Advance(TimeSpan.FromMilliseconds(0.5));
        release.SetResult();
        await EventuallyAsync(() => Task.FromResult(h.Writer.Heartbeats == 1 && clock.Timers == 2),
            "the pump waits for its second heartbeat");

        var reads = clock.Reads;
        _ = Task.Run(() => clock.Advance(TimeSpan.FromMilliseconds(999)));
        await Task.Delay(250);
        (clock.Reads - reads).Should().BeLessThan(100, "a pump half a millisecond from its heartbeat waits for it");

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await EventuallyAsync(() => Task.FromResult(h.Writer.Heartbeats == 2), "the second heartbeat");
    }

    [Theory]
    [InlineData(5_000)]
    [InlineData(0)]
    public async Task A_waiting_successor_stops_intake_first_so_the_close_covers_every_assigned_q(int closeFlushMs)
    {
        await using var h = Build(A, Fast(closeFlushMs: closeFlushMs));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        h.Assign();
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 2, "two observations appended");
        h.Assign();

        var other = await OtherReplicaStoreAsync();
        var waiting = await other.OpenAsync(Instance, B, null, "opt", force: false);
        waiting.Status.Should().Be(ObservationOpenStatus.Wait);
        await h.Run.WaitAsync(Deadline);

        h.Writer.State.Should().Be(ObservationWriterState.Superseding);
        await EventuallyAsync(() => Task.FromResult(!h.CloseReasons.IsEmpty), "the connection was asked to close");
        h.CloseReasons.Should().Equal(SupersededReason);
        (await EntriesAsync()).Should().NotContain(e => Field(e, "g") == "close", "only the endpoint's close may write it");
        h.Assign();
        h.Assign();

        await h.Writer.CloseAsync(CancellationToken.None);

        h.Writer.State.Should().Be(ObservationWriterState.Superseded);
        h.CloseReasons.Should().Equal(SupersededReason);
        h.Budget.UsedBytes.Should().Be(0);
        Field((await EntriesAsync()).Single(e => Field(e, "g") == "close"), "last").Should().Be("5");
        var appended = (await DataEntriesAsync()).Select(e => Field(e, "q")).ToList();
        var opened = await other.OpenAsync(Instance, B, waiting.Generation, "opt", force: false);
        opened.Status.Should().Be(ObservationOpenStatus.Opened);
        var open = (await EntriesAsync()).Last(e => Field(e, "g") == "open");
        Field(open, "s").Should().Be(B.ToString("N"));
        if (closeFlushMs > 0)
        {
            appended.Should().Equal("1", "2", "3", "4", "5");
            Field(open, "priorClosed").Should().Be("1");
        }
        else
        {
            appended.Should().NotContain(["4", "5"]);
            Field(open, "priorClosed").Should().Be("0", "the unwritten tail is reported, not hidden");
        }
    }

    [Fact]
    public async Task A_waiting_successor_seen_by_a_heartbeat_alone_closes_the_connection_and_leaves_the_close_to_close()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        var other = await OtherReplicaStoreAsync();
        var waiting = await other.OpenAsync(Instance, B, null, "opt", force: false);
        await h.Run.WaitAsync(Deadline);

        h.Writer.State.Should().Be(ObservationWriterState.Superseding);
        await EventuallyAsync(() => Task.FromResult(!h.CloseReasons.IsEmpty), "the connection was asked to close");
        h.CloseReasons.Should().Equal(SupersededReason);
        (await EntriesAsync()).Select(e => Field(e, "g")).Should().Equal("open");
        SupersededPaths(h).Should().Equal(ObservationSessionWriter.PendingPath);

        await h.Writer.CloseAsync(CancellationToken.None);

        h.Writer.State.Should().Be(ObservationWriterState.Superseded);
        Field((await EntriesAsync())[^1], "last").Should().Be("0");
        (await other.OpenAsync(Instance, B, waiting.Generation, "opt", force: false)).Status.Should().Be(ObservationOpenStatus.Opened);
        Field((await EntriesAsync()).Last(e => Field(e, "g") == "open"), "priorClosed").Should().Be("1");
    }

    [Fact]
    public async Task A_lost_cursor_while_still_registered_reopens_and_keeps_appending()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        h.Writer.Completed(1);
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the first observation appended");
        var firstId = StreamId.Parse((await DataEntriesAsync())[0].Id!);
        await EventuallyAsync(() => Task.FromResult(h.Writer.CheckpointPosition() == (1, firstId)), "the appended id is recorded");

        await Db.KeyDeleteAsync(ObservationKeys.Cur(Instance));
        var q = h.Assign(applied: false);
        await EventuallyAsync(async () => Opens(await EntriesAsync()).Count == 2, "the chain re-opened");

        await EventuallyAsync(() => Task.FromResult(h.Writer.CheckpointPosition() == (1L, (StreamId?)null)),
            "ids recorded before the re-open are forgotten, they belong to the old chain");

        h.Writer.Completed(q);
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 2, "the second observation appended after re-opening");
        var entries = await EntriesAsync();
        var opens = Opens(entries);
        var second = entries.Single(e => !e["q"].IsNull && Field(e, "q") == "2");
        StreamId.Parse(second.Id!).Should().BeGreaterThan(StreamId.Parse(opens[1].Id!));
        await EventuallyAsync(() => Task.FromResult(h.Writer.CheckpointPosition() == (2, StreamId.Parse(second.Id!))),
            "the new id is recorded");
        h.CloseReasons.Should().BeEmpty();
        h.Writer.State.Should().Be(ObservationWriterState.Open);
    }

    [Fact]
    public async Task A_lost_cursor_seen_by_a_heartbeat_alone_reopens_while_still_registered()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        await Db.KeyDeleteAsync(ObservationKeys.Cur(Instance));

        await EventuallyAsync(async () => (await EntriesAsync()).Count(e => Field(e, "g") == "open") == 2, "the session re-opened");
        (await EntriesAsync()).Should().NotBeEmpty().And.OnlyContain(e => Field(e, "g") == "open" && Field(e, "s") == A.ToString("N"));
        h.RegisteredCalls.Should().BeGreaterThan(0);
        h.CloseReasons.Should().BeEmpty();
        await EventuallyAsync(() => Task.FromResult(h.Writer.State == ObservationWriterState.Open), "the writer is open again");
    }

    [Fact]
    public async Task A_lost_cursor_after_the_registration_moved_stops_the_session()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Registered = false;

        await Db.KeyDeleteAsync(ObservationKeys.Cur(Instance));
        h.Assign();
        await h.Run.WaitAsync(Deadline);

        h.Writer.State.Should().Be(ObservationWriterState.Superseded);
        await EventuallyAsync(() => Task.FromResult(!h.CloseReasons.IsEmpty), "the connection was asked to close");
        h.CloseReasons.Should().Equal(SupersededReason);
        h.RegisteredCalls.Should().BeGreaterThan(0);
        (await EntriesAsync()).Count(e => Field(e, "g") == "open").Should().Be(1);
        (await DataEntriesAsync()).Should().BeEmpty();
        h.Budget.UsedBytes.Should().Be(0);
        SupersededPaths(h).Should().Equal(ObservationSessionWriter.NotCurrentPath);
    }

    [Fact]
    public async Task A_payload_over_its_entry_limit_becomes_a_too_large_marker_with_the_same_q()
    {
        await using var h = Build(A, Fast(maxEntryBytes: 1024, maxSnapshotBytes: 8 * 1024));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        h.Assign(bytes: 2048);
        h.Assign(bytes: 100);
        h.Assign(kind: ObservationOptIn.SnapshotKind, bytes: 2048);
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 3, "three entries appended");

        var data = await DataEntriesAsync();
        data.Select(e => Field(e, "q")).Should().Equal("1", "2", "3");
        Field(data[0], "g").Should().Be("too-large");
        data[0]["f"].IsNull.Should().BeTrue();
        Field(data[0], "m").Should().Be("m1");
        ((byte[])data[1]["f"]!).Length.Should().Be(100);
        ((byte[])data[2]["f"]!).Length.Should().Be(2048, "a snapshot is measured against the snapshot limit");
        await EventuallyAsync(() => Task.FromResult(h.Probe.Seen(ObservationMetrics.PublishDelaySeconds).Count >= 2),
            "the publish delays recorded");
        h.Probe.Seen(ObservationMetrics.PublishDelaySeconds).Should().HaveCount(2,
            "a marker carries no observation, so nothing waited for it");
    }

    [Fact]
    public async Task An_appended_observation_records_how_long_it_waited_for_the_stream()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        h.Assign();

        await EventuallyAsync(() => Task.FromResult(h.Probe.Seen(ObservationMetrics.PublishDelaySeconds).Count == 1),
            "the publish delay recorded");
        var seen = h.Probe.Seen(ObservationMetrics.PublishDelaySeconds)[0];
        seen.Tag("workload").Should().Be(ObservationTestTelemetry.Workload);
        seen.Value.Should().BeApproximately(
            (TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds() - ReceivedAt(1)) / 1000.0, 10,
            "it is measured from when the frame arrived, not from its sequence number");
    }

    [Fact]
    public async Task A_corrupt_cursor_is_repaired_and_the_lost_observation_is_a_gap()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the first observation appended");

        var future = new StreamId(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), 3);
        await Db.HashSetAsync(ObservationKeys.Cur(Instance), "lastId", "0-1");
        await Db.ExecuteAsync("XSETID", (string)ObservationKeys.Stream(Instance)!, future.ToString());
        h.Assign();
        await EventuallyAsync(() => Task.FromResult(h.Writer.Queue.Count == 0), "the refused batch was given up");
        h.Assign();

        await EventuallyAsync(async () => (await DataEntriesAsync()).Any(e => Field(e, "q") == "3"), "appending continues");
        (await DataEntriesAsync()).Select(e => Field(e, "q")).Should().Equal("1", "3");
        h.Writer.State.Should().Be(ObservationWriterState.Open);
    }

    [Fact]
    public async Task An_unreadable_last_id_is_repaired_and_the_batch_is_appended_rather_than_dropped()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the first observation appended");

        await Db.HashSetAsync(ObservationKeys.Cur(Instance), "lastId", "not-an-id");
        h.Assign(bytes: 48);

        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 2, "the batch appended after the repair");
        var second = (await DataEntriesAsync())[1];
        Field(second, "q").Should().Be("2");
        ((byte[])second["f"]!).Length.Should().Be(48);
        h.Writer.State.Should().Be(ObservationWriterState.Open);
    }

    [Theory]
    [InlineData("behind", false)]
    [InlineData("behind", true)]
    [InlineData("unreadable", false)]
    [InlineData("unreadable", true)]
    public async Task Closing_repairs_a_corrupt_cursor_and_still_writes_the_close_marker(string corruption, bool queued)
    {
        await using var h = Build(A, Fast(closeFlushMs: 5_000));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the first observation appended");
        await h.RunCts.CancelAsync();
        await h.Run.WaitAsync(Deadline);

        var future = new StreamId(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), 3);
        if (corruption == "behind")
        {
            await Db.HashSetAsync(ObservationKeys.Cur(Instance), "lastId", "0-1");
            await Db.ExecuteAsync("XSETID", (string)ObservationKeys.Stream(Instance)!, future.ToString());
        }
        else
        {
            await Db.HashSetAsync(ObservationKeys.Cur(Instance), "lastId", "not-an-id");
        }
        if (queued) h.Assign();

        await h.Writer.CloseAsync(CancellationToken.None);

        var expectedLast = queued ? "2" : "1";
        var close = (await EntriesAsync()).Single(e => Field(e, "g") == "close");
        Field(close, "last").Should().Be(expectedLast);
        if (corruption == "behind") StreamId.Parse(close.Id!).Should().BeGreaterThan(future);
        (await DataEntriesAsync()).Select(e => Field(e, "q")).Should()
            .Equal(queued && corruption == "unreadable" ? ["1", "2"] : ["1"], "only a committed refusal loses its batch");
        h.Writer.State.Should().Be(ObservationWriterState.Closed);
    }

    [Fact]
    public async Task Closing_without_a_flush_budget_marks_the_unwritten_tail()
    {
        await using var h = Build(A, Fast(closeFlushMs: 0));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        await h.RunCts.CancelAsync();
        await h.Run.WaitAsync(Deadline);
        h.Assign();
        h.Assign();

        await h.Writer.CloseAsync(CancellationToken.None);

        (await DataEntriesAsync()).Should().BeEmpty();
        var close = (await EntriesAsync()).Single(e => Field(e, "g") == "close");
        Field(close, "last").Should().Be("2");
        (await Store.ReadCursorAsync(Instance))!.LastQ.Should().Be(0);
    }

    [Fact]
    public async Task Closing_flushes_what_is_queued_when_the_budget_allows()
    {
        await using var h = Build(A, Fast(closeFlushMs: 5_000));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        await h.RunCts.CancelAsync();
        await h.Run.WaitAsync(Deadline);
        h.Assign();
        h.Assign();

        await h.Writer.CloseAsync(CancellationToken.None);

        (await DataEntriesAsync()).Select(e => Field(e, "q")).Should().Equal("1", "2");
        Field((await EntriesAsync())[^1], "last").Should().Be("2");
    }

    [Fact]
    public async Task Cancelling_the_run_never_makes_close_throw()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        for (var i = 0; i < 20; i++) h.Assign(bytes: 512);

        await h.RunCts.CancelAsync();
        var run = () => h.Run.WaitAsync(Deadline);
        await run.Should().NotThrowAsync();
        var close = () => h.Writer.CloseAsync(CancellationToken.None);
        await close.Should().NotThrowAsync();
        var cancelledClose = () => h.Writer.CloseAsync(new CancellationToken(canceled: true));
        await cancelledClose.Should().NotThrowAsync();

        Field((await EntriesAsync()).Last(e => Field(e, "g") == "close"), "last").Should().Be("20");
    }

    [Fact]
    public async Task Closing_again_records_only_a_higher_assigned_q()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        await h.Writer.CloseAsync(CancellationToken.None);

        await h.Writer.CloseAsync(CancellationToken.None);
        (await EntriesAsync()).Count(e => Field(e, "g") == "close").Should().Be(1);

        h.Assign();
        await h.Writer.CloseAsync(CancellationToken.None);
        (await EntriesAsync()).Where(e => Field(e, "g") == "close").Select(e => Field(e, "last")).Should().Equal("1", "2");
    }

    [Fact]
    public async Task A_cancelled_close_leaves_the_writer_unclosed_so_closing_again_flushes_and_writes_the_marker()
    {
        await using var h = Build(A, Fast(closeFlushMs: 5_000));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        await h.RunCts.CancelAsync();
        await h.Run.WaitAsync(Deadline);
        h.Assign();

        await h.Writer.CloseAsync(new CancellationToken(canceled: true));

        h.Writer.State.Should().NotBe(ObservationWriterState.Closed);
        (await EntriesAsync()).Should().NotContain(e => Field(e, "g") == "close");

        await h.Writer.CloseAsync(CancellationToken.None);

        h.Writer.State.Should().Be(ObservationWriterState.Closed);
        (await DataEntriesAsync()).Select(e => Field(e, "q")).Should().Equal("1");
        Field((await EntriesAsync()).Single(e => Field(e, "g") == "close"), "last").Should().Be("1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Running_a_writer_already_closed_or_cancelled_writes_nothing(bool closeFirst)
    {
        await using var h = Build(A);
        if (closeFirst) await h.Writer.CloseAsync(CancellationToken.None);
        else await h.RunCts.CancelAsync();

        h.Start();
        await h.Run.WaitAsync(Deadline);

        (await Db.SetContainsAsync(ObservationKeys.Instances, Instance.ToString("N"))).Should().BeFalse();
        (await EntriesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_session_closed_by_someone_else_stops_and_releases_its_queue_bytes()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        var other = await OtherReplicaStoreAsync();
        await other.CloseAsync(Instance, A, lastAssignedQ: 0);
        await h.WaitForAsync(ObservationWriterState.Closed);
        await h.Run.WaitAsync(Deadline);

        h.Assign(bytes: 512).Should().Be(1);
        h.Writer.Queue.Count.Should().Be(0);
        h.Budget.UsedBytes.Should().Be(0);
        (await DataEntriesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_faulted_writer_releases_its_queue_and_close_still_closes_the_chain()
    {
        var time = new FailingTimers();
        await using var h = Build(A, time: time);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        time.Fail = true;
        h.Assign(bytes: 512);
        await h.WaitForAsync(ObservationWriterState.Faulted);
        await h.Run.WaitAsync(Deadline);

        h.Budget.UsedBytes.Should().Be(0);
        h.Assign(bytes: 512);
        h.Writer.Queue.Count.Should().Be(0);
        h.Budget.UsedBytes.Should().Be(0);

        time.Fail = false;
        await h.Writer.CloseAsync(CancellationToken.None);

        h.Writer.State.Should().Be(ObservationWriterState.Closed);
        Field((await EntriesAsync()).Single(e => Field(e, "g") == "close"), "last").Should().Be("2");
    }

    [Fact]
    public async Task An_opt_off_session_writes_only_its_open_and_close_and_neither_heartbeats_nor_registers()
    {
        var options = Fast();
        await using var h = Build(A, options, optIn: ObservationOptIn.Off);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        await h.Run.WaitAsync(Deadline);
        var opened = await CurAsync();

        await Task.Delay(TimeSpan.FromMilliseconds(options.HeartbeatIntervalMilliseconds * 6));

        (await CurAsync()).Should().Equal(opened, "no heartbeat touched hwAt or rev");
        (await Db.SetContainsAsync(ObservationKeys.Instances, Instance.ToString("N"))).Should().BeFalse();
        await h.Writer.CloseAsync(CancellationToken.None);

        var entries = await EntriesAsync();
        entries.Select(e => Field(e, "g")).Should().Equal("open", "close");
        Field(entries[0], "opt").Should().Be(ObservationOptIn.OffOpt);
        Field(entries[1], "last").Should().Be("0");
        (await Db.SetContainsAsync(ObservationKeys.Instances, Instance.ToString("N"))).Should().BeFalse();
        h.Writer.State.Should().Be(ObservationWriterState.Closed);
    }

    [Fact]
    public async Task A_replicating_successor_opens_at_once_over_a_live_opt_off_session_whose_close_then_writes_nothing()
    {
        await using var off = Build(A, Fast(graceMs: 60_000), optIn: ObservationOptIn.Off);
        off.Start();
        await off.WaitForAsync(ObservationWriterState.Open);
        await using var successor = Build(B, Fast(graceMs: 60_000));
        successor.Start();

        await successor.WaitForAsync(ObservationWriterState.Open);
        var open = (await EntriesAsync()).Last(e => Field(e, "g") == "open");
        Field(open, "s").Should().Be(B.ToString("N"));
        Field(open, "prior").Should().Be(A.ToString("N"));
        Field(open, "priorClosed").Should().Be("0");
        var entries = (await EntriesAsync()).Length;

        await off.Writer.CloseAsync(CancellationToken.None);

        off.Writer.State.Should().Be(ObservationWriterState.Closed);
        off.RegisteredCalls.Should().Be(1, "an opt-off writer asks only before its one open, and never re-opens");
        off.CloseReasons.Should().BeEmpty();
        (await EntriesAsync()).Should().HaveCount(entries);
        (await Store.ReadCursorAsync(Instance))!.SessionId.Should().Be(B);
        successor.Writer.State.Should().Be(ObservationWriterState.Open);
    }

    [Fact]
    public async Task The_run_never_waits_for_the_connection_to_close_even_when_closing_waits_for_close()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedInside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = Build(A);
        h.OnClose = async _ =>
        {
            await h.Writer.CloseAsync(CancellationToken.None);
            closedInside.TrySetResult();
            await release.Task;
        };
        try
        {
            h.Start();
            await h.WaitForAsync(ObservationWriterState.Open);
            h.Assign();

            var other = await OtherReplicaStoreAsync();
            await other.OpenAsync(Instance, B, null, "opt", force: false);

            await h.Run.WaitAsync(Deadline);
            await closedInside.Task.WaitAsync(Deadline);
            h.Writer.State.Should().Be(ObservationWriterState.Superseded);
            await EventuallyAsync(() => Task.FromResult(!h.CloseReasons.IsEmpty), "the connection was asked to close");
            h.CloseReasons.Should().Equal(SupersededReason);
            Field((await EntriesAsync()).Single(e => Field(e, "g") == "close"), "last").Should().Be("1");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Redis_errors_keep_observations_queued_until_the_writer_can_open_and_append()
    {
        using var admin = await AdminAsync();
        var adminDb = admin.GetDatabase();
        var user = $"obs-writer-{Guid.NewGuid():N}";
        await adminDb.ExecuteAsync("ACL", "SETUSER", user, "on", ">pw", "~*", "&*", "+@all", "-hgetall");
        try
        {
            using var restricted = await ConnectAsAsync(user);
            await using var h = Build(A, store: new RedisObservationStore(restricted, ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance));
            await adminDb.ExecuteAsync("ACL", "LOG", "RESET");
            h.Assign();
            h.Assign();
            h.Start();

            await EventuallyAsync(async () => await DeniedAsync(adminDb, user, "hgetall") >= 3, "open was retried after errors");
            h.Writer.State.Should().Be(ObservationWriterState.Opening);
            h.Writer.Queue.Count.Should().Be(2);
            (await EntriesAsync()).Should().BeEmpty();

            await adminDb.ExecuteAsync("ACL", "SETUSER", user, "+hgetall");
            await h.WaitForAsync(ObservationWriterState.Open);
            await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 2, "queued observations appended");
            (await DataEntriesAsync()).Select(e => Field(e, "q")).Should().Equal("1", "2");
        }
        finally
        {
            await adminDb.ExecuteAsync("ACL", "DELUSER", user);
        }
    }

    [Fact]
    public async Task An_append_refused_for_a_reason_other_than_memory_backs_off_without_pausing_and_is_appended_later()
    {
        using var admin = await AdminAsync();
        var adminDb = admin.GetDatabase();
        var user = $"obs-writer-{Guid.NewGuid():N}";
        await adminDb.ExecuteAsync("ACL", "SETUSER", user, "on", ">pw", "~*", "&*", "+@all");
        try
        {
            using var restricted = await ConnectAsAsync(user);
            await using var h = Build(A, store: new RedisObservationStore(restricted, ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance));
            h.Start();
            await h.WaitForAsync(ObservationWriterState.Open);

            await adminDb.ExecuteAsync("ACL", "SETUSER", user, "-xadd");
            await adminDb.ExecuteAsync("ACL", "LOG", "RESET");
            h.Assign(bytes: 64);

            await EventuallyAsync(async () => await DeniedAsync(adminDb, user, "xadd") >= 3, "the append itself was retried");
            h.Writer.HasBeenIn(ObservationWriterState.Paused).Should().BeFalse();
            h.Writer.Queue.Count.Should().Be(1);
            (await DataEntriesAsync()).Should().BeEmpty();
            ((string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "paused")).Should().BeNullOrEmpty();

            await adminDb.ExecuteAsync("ACL", "SETUSER", user, "+xadd");

            await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the kept observation appended");
            var data = (await DataEntriesAsync()).Single();
            Field(data, "q").Should().Be("1");
            data["g"].IsNull.Should().BeTrue("the observation was kept, not dropped");
            ((byte[])data["f"]!).Length.Should().Be(64);
            h.Writer.HasBeenIn(ObservationWriterState.Paused).Should().BeFalse();
            h.Writer.State.Should().Be(ObservationWriterState.Open);
        }
        finally
        {
            await adminDb.ExecuteAsync("ACL", "DELUSER", user);
        }
    }

    [Fact]
    public async Task Redis_out_of_memory_pauses_the_writer_until_the_limit_is_lifted()
    {
        using var admin = await AdminAsync();
        var server = admin.GetServer(admin.GetEndPoints()[0]);
        var maxMemory = (string)(await server.ConfigGetAsync("maxmemory")).Single().Value!;
        var policy = (string)(await server.ConfigGetAsync("maxmemory-policy")).Single().Value!;
        await using var h = Build(A, Fast(oomRetryMinSeconds: 3, oomRetryMaxSeconds: 12));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        try
        {
            await server.ConfigSetAsync("maxmemory-policy", "noeviction");
            var refusedAppends = await RejectedCallsAsync(server, "xadd");
            await server.ConfigSetAsync("maxmemory", Math.Max(1, await UsedMemoryAsync(server) / 2).ToString());

            h.Assign(bytes: 64);
            await h.WaitForAsync(ObservationWriterState.Paused);
            PausedWriters(h).Should().Be(1);
            h.Writer.PausedFor.Should().NotBeNull();
            h.Assign(bytes: 64);
            await EventuallyAsync(async () => await RejectedCallsAsync(server, "xadd") >= refusedAppends + 2,
                "an append retried while memory is still short was refused");
            h.Writer.State.Should().Be(ObservationWriterState.Paused);

            await server.ConfigSetAsync("maxmemory", maxMemory);
            await EventuallyAsync(async () => (string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "paused") == "oom",
                "heartbeats report the pause once Redis accepts them");
            await EventuallyAsync(() => Task.FromResult(h.Writer.State == ObservationWriterState.Open), "the writer resumed");
            PausedWriters(h).Should().Be(0);
            h.Writer.PausedFor.Should().BeNull();
            h.Assign(bytes: 64);

            await EventuallyAsync(async () => (await DataEntriesAsync()).Any(e => Field(e, "q") == "3"), "appending resumed");
            var data = await DataEntriesAsync();
            data.Select(e => long.Parse(Field(e, "q"))).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
            data[..^1].Should().NotBeEmpty().And.OnlyContain(e => Field(e, "g") == "paused");
            Field(data[^2], "q").Should().Be("2", "the drops share markers, the last of them at q 2");
            Field(data[^1], "q").Should().Be("3");
            ((byte[])data[^1]["f"]!).Length.Should().Be(64);
            await EventuallyAsync(async () => (string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "paused") == string.Empty,
                "heartbeats clear the pause");
        }
        finally
        {
            await server.ConfigSetAsync("maxmemory", maxMemory);
            await server.ConfigSetAsync("maxmemory-policy", policy);
        }
    }

    [Fact]
    public async Task A_writer_disposed_after_a_close_that_failed_leaves_no_pause_and_no_bytes_behind()
    {
        using var admin = await AdminAsync();
        var server = admin.GetServer(admin.GetEndPoints()[0]);
        var maxMemory = (string)(await server.ConfigGetAsync("maxmemory")).Single().Value!;
        var policy = (string)(await server.ConfigGetAsync("maxmemory-policy")).Single().Value!;
        await using var h = Build(A, Fast(oomRetryMinSeconds: 3, oomRetryMaxSeconds: 12));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign(bytes: 64);
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the first observation appended");
        await EventuallyAsync(() =>
        {
            h.Probe.Collect(fresh: true);
            return Task.FromResult(h.Probe.Latest(ObservationMetrics.BytesGauge).Count == 1);
        }, "the append measured its stream");
        try
        {
            await server.ConfigSetAsync("maxmemory-policy", "noeviction");
            await server.ConfigSetAsync("maxmemory", Math.Max(1, await UsedMemoryAsync(server) / 2).ToString());
            h.Assign(bytes: 64);
            await h.WaitForAsync(ObservationWriterState.Paused);
            PausedWriters(h).Should().Be(1);

            await h.Writer.CloseAsync(CancellationToken.None);
            h.Writer.State.Should().NotBe(ObservationWriterState.Closed);
            await h.Writer.DisposeAsync();
        }
        finally
        {
            await server.ConfigSetAsync("maxmemory", maxMemory);
            await server.ConfigSetAsync("maxmemory-policy", policy);
        }

        PausedWriters(h).Should().Be(0, "a writer that is gone is not paused");
        h.Probe.Collect(fresh: true);
        h.Probe.Latest(ObservationMetrics.BytesGauge).Should().BeEmpty("a writer that is gone measures nothing");
    }

    [Fact]
    public async Task Every_committed_append_hints_the_other_replicas_once_and_names_the_instance()
    {
        await using var h = Build(A);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);

        for (var n = 1; n <= 3; n++)
        {
            h.Assign();
            var appended = n;
            await EventuallyAsync(async () => (await DataEntriesAsync()).Length == appended, $"observation {n} appended");
            await EventuallyAsync(() => Task.FromResult(h.Hints.Hinted.Count == appended), $"append {n} hinted");
        }

        var heartbeats = h.Writer.Heartbeats;
        await EventuallyAsync(() => Task.FromResult(h.Writer.Heartbeats > heartbeats + 3), "the writer heartbeat a while");
        h.Hints.Hinted.Should().Equal([Instance, Instance, Instance], "a heartbeat appends no entry and hints nothing");
    }

    [Fact]
    public async Task An_append_refused_as_not_current_hints_nothing()
    {
        await using var h = Build(A, Fast(heartbeatMs: 60_000));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Registered = false;

        await Db.KeyDeleteAsync(ObservationKeys.Cur(Instance));
        h.Assign();
        await h.Run.WaitAsync(Deadline);

        h.Writer.State.Should().Be(ObservationWriterState.Superseded);
        h.Writer.Heartbeats.Should().Be(0, "only the append met the missing cursor");
        h.Hints.Hinted.Should().BeEmpty("nothing was committed, so nothing is there to read");
    }

    [Fact]
    public async Task Entries_a_close_flushes_are_hinted_too()
    {
        await using var h = Build(A, Fast(closeFlushMs: 5_000));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        await h.RunCts.CancelAsync();
        await h.Run.WaitAsync(Deadline);
        h.Assign();
        h.Assign();

        await h.Writer.CloseAsync(CancellationToken.None);

        (await DataEntriesAsync()).Should().HaveCount(2);
        h.Hints.Hinted.Should().NotBeEmpty().And.OnlyContain(id => id == Instance);
    }

    [Fact]
    public async Task A_paused_writer_resuming_on_an_empty_batch_hints_nothing()
    {
        using var admin = await AdminAsync();
        var server = admin.GetServer(admin.GetEndPoints()[0]);
        var maxMemory = (string)(await server.ConfigGetAsync("maxmemory")).Single().Value!;
        var policy = (string)(await server.ConfigGetAsync("maxmemory-policy")).Single().Value!;
        await using var h = Build(A, Fast(oomRetryMinSeconds: 3, oomRetryMaxSeconds: 6));
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the first observation appended");
        await EventuallyAsync(() => Task.FromResult(h.Hints.Hinted.Count == 1), "the first append hinted");
        try
        {
            await server.ConfigSetAsync("maxmemory-policy", "noeviction");
            await server.ConfigSetAsync("maxmemory", Math.Max(1, await UsedMemoryAsync(server) / 2).ToString());
            h.Assign(bytes: 64);
            await h.WaitForAsync(ObservationWriterState.Paused);
            await server.ConfigSetAsync("maxmemory", maxMemory);
            var future = new StreamId(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), 3);
            await Db.HashSetAsync(ObservationKeys.Cur(Instance), "lastId", "0-1");
            await Db.ExecuteAsync("XSETID", (string)ObservationKeys.Stream(Instance)!, future.ToString());

            await EventuallyAsync(() => Task.FromResult(h.Writer.State == ObservationWriterState.Open), "the writer resumed");
            h.Writer.Queue.Count.Should().Be(0);
            h.Hints.Hinted.Should().HaveCount(1, "neither the refused batch nor the empty one that resumed added an entry");
        }
        finally
        {
            await server.ConfigSetAsync("maxmemory", maxMemory);
            await server.ConfigSetAsync("maxmemory-policy", policy);
        }
    }

    [Fact]
    public async Task A_writer_whose_connection_died_under_an_append_swaps_its_write_permission_before_it_appends_again()
    {
        var (writerStore, writerConnection) = await WriterStoreAsync();
        await using var h = Build(A, Fast(heartbeatMs: 600_000), store: writerStore);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the first observation appended");
        var permission = await PermissionAsync();

        await HoldThenKillAsync(writerConnection, () => h.Assign());

        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 2, "the held batch appended on the new connection");
        (await PermissionAsync()).Should().NotBe(permission);
        h.Assign();
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 3, "the session keeps appending");
        (await DataEntriesAsync()).Select(e => Field(e, "q")).Should().Equal("1", "2", "3");
        h.Writer.State.Should().Be(ObservationWriterState.Open);
    }

    [Fact]
    public async Task A_writer_whose_connection_died_under_a_heartbeat_swaps_its_write_permission_before_the_next_one()
    {
        var (writerStore, writerConnection) = await WriterStoreAsync();
        await using var h = Build(A, Fast(heartbeatMs: 50), store: writerStore);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        var permission = await PermissionAsync();
        var hwAt = (long)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "hwAt");

        await HoldThenKillAsync(writerConnection, () => { });

        await EventuallyAsync(async () => (long)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "hwAt") > hwAt,
            "a heartbeat landed on the new connection");
        (await PermissionAsync()).Should().NotBe(permission);
        h.Writer.State.Should().Be(ObservationWriterState.Open);
    }

    [Fact]
    public async Task An_observation_completed_while_the_idle_pump_arms_its_wait_is_appended_without_waiting_for_a_heartbeat()
    {
        var time = new IdleWaitHook(TimeSpan.FromMinutes(1));
        await using var h = Build(A, Fast(heartbeatMs: 600_000), time: time);
        time.OnIdleWait = () => h.Assign();
        h.Start();

        await EventuallyAsync(() => Task.FromResult(time.Fired), "the idle pump armed its wait");
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the observation completed meanwhile appended");
        h.Writer.Heartbeats.Should().Be(0);
    }

    [Fact]
    public async Task A_write_cancelled_in_flight_makes_the_close_flush_swap_the_write_permission_first()
    {
        var (writerStore, writerConnection) = await WriterStoreAsync();
        await using var h = Build(A, Fast(heartbeatMs: 600_000, closeFlushMs: 5_000), store: writerStore);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the first observation appended");

        await HoldThenKillAsync(writerConnection, () => h.Assign(), async () =>
        {
            await h.RunCts.CancelAsync();
            await h.Run.WaitAsync(Deadline);
        });
        await ConnectedAsync(writerConnection);
        await h.Writer.CloseAsync(CancellationToken.None);

        await AssertFlushedAfterAFenceAsync(expectedQs: ["1", "2"]);
    }

    [Fact]
    public async Task A_heartbeat_cancelled_in_flight_makes_the_close_flush_swap_the_write_permission_first()
    {
        var (writerStore, writerConnection) = await WriterStoreAsync();
        await using var h = Build(A, Fast(heartbeatMs: 50, closeFlushMs: 5_000), store: writerStore);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the first observation appended");

        await HoldThenKillAsync(writerConnection, () => { }, async () =>
        {
            await h.RunCts.CancelAsync();
            await h.Run.WaitAsync(Deadline);
        });
        await ConnectedAsync(writerConnection);
        h.Assign();
        await h.Writer.CloseAsync(CancellationToken.None);

        await AssertFlushedAfterAFenceAsync(expectedQs: ["1", "2"]);
    }

    [Fact]
    public async Task A_flush_cancelled_by_its_close_makes_the_next_close_swap_the_write_permission_first()
    {
        var (writerStore, writerConnection) = await WriterStoreAsync();
        await using var h = Build(A, Fast(heartbeatMs: 600_000, closeFlushMs: 5_000), store: writerStore);
        h.Start();
        await h.WaitForAsync(ObservationWriterState.Open);
        h.Assign();
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 1, "the first observation appended");
        await h.RunCts.CancelAsync();
        await h.Run.WaitAsync(Deadline);
        h.Assign();
        using var closeCts = new CancellationTokenSource();
        Task closing = Task.CompletedTask;

        await HoldThenKillAsync(writerConnection, () => closing = h.Writer.CloseAsync(closeCts.Token), async () =>
        {
            await closeCts.CancelAsync();
            await closing.WaitAsync(Deadline);
        });
        await ConnectedAsync(writerConnection);
        h.Writer.State.Should().NotBe(ObservationWriterState.Closed);
        await h.Writer.CloseAsync(CancellationToken.None);

        await AssertFlushedAfterAFenceAsync(expectedQs: ["1", "2"]);
    }

    private async Task AssertFlushedAfterAFenceAsync(string[] expectedQs)
    {
        var entries = await EntriesAsync();
        var data = entries.Where(e => !e["q"].IsNull).ToArray();
        data.Select(e => Field(e, "q")).Should().Equal(expectedQs);
        StreamId.Parse(data[1].Id.ToString()!).Milliseconds.Should().BeGreaterThan(StreamId.Parse(data[0].Id.ToString()!).Milliseconds);
        Field(entries[^1], "g").Should().Be("close");
    }

    private static Task ConnectedAsync(IConnectionMultiplexer connection) =>
        EventuallyAsync(async () =>
        {
            try
            {
                await connection.GetDatabase().PingAsync();
                return true;
            }
            catch (RedisException)
            {
                return false;
            }
        }, "the writer's connection is back");

    private async Task<(RedisObservationStore Store, IConnectionMultiplexer Connection)> WriterStoreAsync()
    {
        var connection = await OtherConnectionAsync();
        return (new RedisObservationStore(connection, ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance), connection);
    }

    private async Task<string> PermissionAsync() =>
        (await CurAsync()).Keys.Single(k => k.StartsWith("w:", StringComparison.Ordinal));

    private async Task HoldThenKillAsync(IConnectionMultiplexer writerConnection, Action trigger, Func<Task>? whileHeld = null)
    {
        using var admin = await AdminAsync();
        var adminDb = admin.GetDatabase();
        var clientId = (long)await writerConnection.GetDatabase().ExecuteAsync("CLIENT", "ID");
        try
        {
            await adminDb.ExecuteAsync("CLIENT", "PAUSE", "20000", "WRITE");
            trigger();
            await EventuallyAsync(async () => await BlockedClientsAsync(adminDb) > 0, "the write is held by the pause");
            if (whileHeld is not null) await whileHeld();
            await adminDb.ExecuteAsync("CLIENT", "KILL", "ID", clientId.ToString());
        }
        finally
        {
            await adminDb.ExecuteAsync("CLIENT", "UNPAUSE");
        }
    }

    private Harness Build(Guid session, WorkloadObservationReplicationOptions? options = null, ObservationOptIn? optIn = null,
        RedisObservationStore? store = null, TimeProvider? time = null, long? registeredAt = null, long? generation = null,
        Func<CancellationToken, Task<long>>? countInstances = null)
    {
        options ??= Fast();
        time ??= TimeProvider.System;
        var h = new Harness { Budget = new ObservationProcessBudget(options.WriterQueueProcessBytes) };
        var shares = new ObservationShareProvider(countInstances ?? (_ => Task.FromResult(1L)), Microsoft.Extensions.Options.Options.Create(options),
            TimeProvider.System,
            h.Probe.Metrics, NullLogger<ObservationShareProvider>.Instance);
        var queue = new ObservationWriteQueue(options.WriterQueueBytes, h.Budget);
        h.Writer = new ObservationSessionWriter(Instance, ObservationTestTelemetry.Workload, session, optIn ?? OptIn, store ?? Store, shares, queue, options,
            ct =>
            {
                Interlocked.Increment(ref h.RegisteredCalls);
                return h.OnRegisteredCheck?.Invoke() ?? Task.FromResult(h.Registered);
            },
            reason =>
            {
                h.CloseReasons.Enqueue(reason);
                return h.OnClose?.Invoke(reason) ?? Task.CompletedTask;
            },
            time, registeredAt ?? time.GetTimestamp(), generation, h.Hints, h.Probe.Metrics, NullLogger.Instance);
        return h;
    }

    private static IReadOnlyList<string> SupersededPaths(Harness h)
    {
        var closes = h.Probe.Seen(ObservationMetrics.SupersededClosesTotal);
        closes.Should().NotBeEmpty().And.OnlyContain(m => m.Tag("workload") == ObservationTestTelemetry.Workload);
        return [.. closes.Select(m => m.Tag("path"))];
    }

    private static double PausedWriters(Harness h) =>
        h.Probe.Seen(ObservationMetrics.WriterPausedGauge).Where(m => m.Tag("reason") == ObservationMetrics.OomReason)
            .Sum(m => m.Value);

    private static bool IsInstanceId(string value) => Guid.TryParse(value, out _);

    private static readonly ObservationOptIn OptIn = new(new HashSet<string> { "k" }, Reeve.PluginAbstractions.ObservedTelemetry.None, "opt");

    private static WorkloadObservationReplicationOptions Fast(int graceMs = 300, int closeFlushMs = 200, long maxEntryBytes = 8 * MiB,
        long maxSnapshotBytes = 8 * MiB, int oomRetryMinSeconds = 3, int oomRetryMaxSeconds = 6, int heartbeatMs = 50) => new()
    {
        TotalBudgetBytes = 64 * MiB,
        PerStreamBudgetBytes = 64 * MiB,
        MaxEntryBytes = maxEntryBytes,
        MaxSnapshotBytes = maxSnapshotBytes,
        BatchIntervalMilliseconds = 5,
        HeartbeatIntervalMilliseconds = heartbeatMs,
        OpenRetryMilliseconds = 20,
        HandoverGraceMilliseconds = graceMs,
        CloseFlushMilliseconds = closeFlushMs,
        InstanceRegistrationSeconds = 1,
        OomRetryMinSeconds = oomRetryMinSeconds,
        OomRetryMaxSeconds = oomRetryMaxSeconds,
    };

    private static List<StreamEntry> Opens(StreamEntry[] entries) =>
        [.. entries.Where(e => Field(e, "g") == "open" && Field(e, "s") == A.ToString("N"))];

    private static long ReceivedAt(long q) => 1_726_531_200_000 + q;

    private async Task<Dictionary<string, string?>> CurAsync() =>
        (await Db.HashGetAllAsync(ObservationKeys.Cur(Instance))).ToDictionary(e => (string)e.Name!, e => (string?)e.Value);

    private async Task<StreamEntry[]> DataEntriesAsync() => (await EntriesAsync()).Where(e => !e["q"].IsNull).ToArray();

    private async Task<IConnectionMultiplexer> AdminAsync()
    {
        var config = ConfigurationOptions.Parse(_connectionString);
        config.AllowAdmin = true;
        config.AbortOnConnectFail = false;
        return await ConnectionMultiplexer.ConnectAsync(config);
    }

    private async Task<IConnectionMultiplexer> ConnectAsAsync(string user)
    {
        var config = ConfigurationOptions.Parse(_connectionString);
        config.User = user;
        config.Password = "pw";
        config.AbortOnConnectFail = false;
        return await ConnectionMultiplexer.ConnectAsync(config);
    }

    private static async Task<long> UsedMemoryAsync(IServer server) =>
        long.Parse((await server.InfoAsync("memory")).SelectMany(g => g).First(p => p.Key == "used_memory").Value);

    private static async Task<long> RejectedCallsAsync(IServer server, string command)
    {
        var stats = (await server.InfoAsync("commandstats")).SelectMany(g => g).FirstOrDefault(p => p.Key == $"cmdstat_{command}").Value;
        var rejected = stats?.Split(',').Select(part => part.Split('=')).FirstOrDefault(kv => kv[0] == "rejected_calls");
        return rejected is null ? 0 : long.Parse(rejected[1]);
    }

    private static async Task<long> BlockedClientsAsync(IDatabase adminDb)
    {
        var info = (string)(await adminDb.ExecuteAsync("INFO", "clients"))!;
        var line = info.Split('\n').Select(l => l.Trim()).First(l => l.StartsWith("blocked_clients:", StringComparison.Ordinal));
        return long.Parse(line["blocked_clients:".Length..]);
    }

    private static async Task<long> DeniedAsync(IDatabase adminDb, string user, string command)
    {
        var log = (RedisResult[])(await adminDb.ExecuteAsync("ACL", "LOG"))!;
        return log.Select(entry => ((RedisResult[])entry!).Chunk(2).ToDictionary(pair => (string)pair[0]!, pair => pair[1]))
            .Where(fields => (string?)fields["username"] == user && (string?)fields["object"] == command)
            .Sum(fields => (long)fields["count"]);
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!await condition())
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException($"Timed out waiting until {what}.");
            await Task.Delay(10);
        }
    }

    private async Task StepHeartbeatAsync(Harness h, CountingClock clock, int n)
    {
        var rev = (await CurAsync()).GetValueOrDefault("rev");
        var timers = clock.Timers;
        clock.Advance(TimeSpan.FromSeconds(1));
        await EventuallyAsync(async () => h.Writer.Heartbeats == n && (await CurAsync()).GetValueOrDefault("rev") != rev,
            $"heartbeat {n} refreshed liveness");
        await EventuallyAsync(() => Task.FromResult(clock.Timers > timers), $"the pump waits for heartbeat {n + 1}");
    }

    private sealed class SteppedClock : TimeProvider
    {
        private long _timestamp = TimeProvider.System.GetTimestamp();

        public void Advance(TimeSpan by) => Interlocked.Add(ref _timestamp, (long)(by.TotalSeconds * TimestampFrequency));

        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
    }

    private sealed class CountingClock : TimeProvider
    {
        private readonly FakeTimeProvider _fake = new();
        private long _reads;
        private int _timers;

        public long Reads => Interlocked.Read(ref _reads);

        public int Timers => Volatile.Read(ref _timers);

        public void Advance(TimeSpan by) => _fake.Advance(by);

        public override long TimestampFrequency => _fake.TimestampFrequency;

        public override long GetTimestamp()
        {
            Interlocked.Increment(ref _reads);
            return _fake.GetTimestamp();
        }

        public override DateTimeOffset GetUtcNow() => _fake.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _fake.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    private sealed class IdleWaitHook(TimeSpan atLeast) : TimeProvider
    {
        private int _fired;

        public Action? OnIdleWait { get; set; }

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime >= atLeast && Interlocked.Exchange(ref _fired, 1) == 0) OnIdleWait?.Invoke();
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class FailingTimers : TimeProvider
    {
        public volatile bool Fail;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            Fail ? throw new InvalidOperationException("Timers are failing.") : base.CreateTimer(callback, state, dueTime, period);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public readonly ConcurrentQueue<string> CloseReasons = new();
        public readonly CancellationTokenSource RunCts = new();
        public volatile bool Registered = true;
        public int RegisteredCalls;
        public Func<string, Task>? OnClose;
        public Func<Task<bool>>? OnRegisteredCheck;
        public ObservationSessionWriter Writer = null!;
        public ObservationProcessBudget Budget = null!;
        public readonly ObservationMeterProbe Probe = new();
        public readonly RecordingHints Hints = new();
        public Task Run = Task.CompletedTask;
        private long _assigned;

        public void Start() => Run = Writer.RunAsync(RunCts.Token);

        public long Assign(string kind = "k", int bytes = 16, bool applied = true)
        {
            var n = Interlocked.Increment(ref _assigned);
            var q = Writer.Assign(kind, $"m{n}", ReceivedAt(n), Encoding.UTF8.GetBytes(new string('x', bytes)));
            if (applied) Writer.Completed(q);
            return q;
        }

        public Task WaitForAsync(ObservationWriterState state) => Writer.WaitForStateAsync(state, CancellationToken.None).WaitAsync(Deadline);

        public async ValueTask DisposeAsync()
        {
            await RunCts.CancelAsync();
            await Writer.DisposeAsync();
            RunCts.Dispose();
            Probe.Dispose();
        }
    }

    private sealed class RecordingHints : IObservationAppendHints
    {
        private readonly ConcurrentQueue<Guid> _hinted = new();

        public IReadOnlyList<Guid> Hinted => [.. _hinted];

        public void Appended(Guid instanceId, string workloadId) => _hinted.Enqueue(instanceId);
    }
}
