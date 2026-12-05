using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationInstanceReaderTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis), IAsyncLifetime
{
    private const string LocalOpt = "local-opt";
    private const string WorkloadId = "wl-1";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid Plugin = Guid.NewGuid();

    private readonly ManualTime _time = new(DateTimeOffset.Parse("2026-09-17T10:00:00Z"));
    private readonly ObservationLocalSessions _localSessions = new(TimeProvider.System);
    private readonly IWorkloadSessionRegistry _registry = Substitute.For<IWorkloadSessionRegistry>();
    private readonly ObservationMeterProbe _probe = new();
    private ObservationDispatchGate _gate = null!;

    public new async ValueTask DisposeAsync()
    {
        _probe.Dispose();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task Every_gap_the_consumer_hears_is_counted_and_the_replica_reports_its_view_holed()
    {
        var consumer = new RecordingConsumer();
        var reader = Reader(consumer);
        try
        {
            await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
            await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
            await Store.AppendAsync(Instance, A, [Dropped(2, ObservationDrop.Overflow), Data(3)], assignedQ: 3,
                shareBytes: 8 * MiB);

            await PumpAsync(reader, () => consumer.Gaps.Count > 1 && consumer.Observations.Count == 2);

            var gaps = _probe.Seen(ObservationMetrics.GapsTotal);
            gaps.Select(m => m.Tag("reason")).Should().Equal("cold-start", "writer-overflow");
            gaps.Should().NotBeEmpty().And.OnlyContain(m => m.Tag("workload") == WorkloadId);
            var behind = _probe.Seen(ObservationMetrics.BehindOwnerSeconds);
            behind.Should().NotBeEmpty("a replicated view measures how far it stands behind the owner");
            behind.Should().NotBeEmpty().And.OnlyContain(m => m.Tag("workload") == WorkloadId && m.Value >= 0);

            _probe.Collect();
            _probe.Latest(ObservationMetrics.IncompleteGauge).Should().ContainSingle(m =>
                m.Tag("workload") == WorkloadId && m.Tag("side") == ObservationMetrics.ReplicaSide && m.Value == 1);
            _probe.TagValues().Should().NotBeEmpty().And.OnlyContain(value => !IsInstanceId(value));
        }
        finally
        {
            await reader.DisposeAsync();
        }

        _probe.Collect(fresh: true);
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should().BeEmpty("a reader that stopped reports nothing");
    }

    [Fact]
    public async Task A_reader_bound_to_an_older_load_of_the_plugin_calls_neither_that_load_nor_the_one_running_now()
    {
        var running = new RecordingConsumer();
        await using var reader = ReaderOnAnotherLoad(running);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);

        for (var round = 0; round < 20; round++)
        {
            await PollOnceAsync(reader);
            _time.Advance(TimeSpan.FromSeconds(2));
            await Task.Delay(25);
        }

        running.Observations.Should().BeEmpty("the reader was bound to a load that no longer runs");
        running.Gaps.Should().BeEmpty();
        _probe.Seen(ObservationMetrics.GapsTotal).Select(m => m.Tag("reason")).Should().Contain("observer-failed",
            "an entry that reached no plugin is a hole, which a handover must not vouch past");
    }

    [Fact]
    public async Task A_reader_bound_to_an_older_load_does_not_read_the_checkpoint_every_poll()
    {
        await using var reader = ReaderOnAnotherLoad(new RecordingConsumer(), restorable: true);
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{\"state\":1}", 8 * MiB);
        await PollOnceAsync(reader);
        var reads = _probe.Seen(ObservationMetrics.CheckpointAgeSeconds).Count;

        for (var round = 0; round < 5; round++)
        {
            await PollOnceAsync(reader);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        _probe.Seen(ObservationMetrics.CheckpointAgeSeconds).Should().HaveCount(reads,
            "a reader that can no longer restore waits to be replaced instead of reading Redis every poll");
    }

    [Fact]
    public async Task Deliveries_arrive_in_q_order_with_every_field_intact()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A,
            [
                new ObservationEntry(1, "state", "msg-1", 1_726_531_200_111, ObservationDrop.None, Encoding.UTF8.GetBytes("{\"v\":1}")),
                new ObservationEntry(2, "matterClusterEvent", "msg-2", 1_726_531_200_222, ObservationDrop.None,
                    Encoding.UTF8.GetBytes("{\"v\":\"z\\u017c\"}")),
            ], assignedQ: 2, shareBytes: 8 * MiB);

        await PumpAsync(reader, () => consumer.Observations.Count == 2);

        consumer.Observations.Select(o => o.Sequence).Should().Equal(1, 2);
        var first = consumer.Observations[0];
        first.Instance.Should().Be(new WorkloadInstanceRef(Instance, WorkloadId));
        first.SessionId.Should().Be(A);
        first.FrameKind.Should().Be("state");
        first.MessageId.Should().Be("msg-1");
        first.PayloadJson.Should().Be("{\"v\":1}");
        first.ReceivedAtUtc.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1_726_531_200_111));
        consumer.Observations[1].FrameKind.Should().Be("matterClusterEvent");
        consumer.Observations[1].PayloadJson.Should().Be("{\"v\":\"z\\u017c\"}");
        reader.Availability.Should().Be(ObservationAvailability.Replicated);
    }

    [Fact]
    public async Task A_view_of_the_reader_ages_its_lag_from_the_cursor_read_not_from_the_later_apply()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await PumpAsync(reader, () => reader.Availability == ObservationAvailability.Replicated);

        var batch = await Store.ReadCursorsAsync([Instance]);
        var polledAt = _time.GetTimestamp();
        var request = await reader.PrepareAsync(batch.Cursors[Instance], batch.RedisTime, polledAt, 100, CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(5));
        var entries = await Store.ReadEntriesAsync(request.InstanceId, request.After, request.Count, CancellationToken.None);
        await reader.ApplyReadAsync(entries, request.Count, CancellationToken.None);

        var freshness = await View(reader).GetFreshnessAsync(Instance);

        freshness.BehindOwner.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(5),
            "the round read the cursor before the clock advanced, not after the apply that followed it");
    }

    [Fact]
    public async Task A_sequence_the_owner_could_not_append_reaches_the_consumer_as_a_gap()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.AppendAsync(Instance, A, [Dropped(2, ObservationDrop.Overflow), Data(3)], assignedQ: 3, shareBytes: 8 * MiB);

        await PumpAsync(reader, () => consumer.Gaps.Count > 1 && consumer.Observations.Count == 2);

        consumer.Gaps.Select(g => g.Reason).Should()
            .Equal(ObservationGapReason.ColdStart, ObservationGapReason.WriterOverflow);
        consumer.Gaps[1].Instance.Should().Be(new WorkloadInstanceRef(Instance, WorkloadId));
        consumer.Observations.Select(o => o.Sequence).Should().Equal(1, 3);
        reader.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task A_cold_start_with_no_checkpoint_reports_it_and_reads_from_the_beginning()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);

        await PumpAsync(reader, () => consumer.Observations.Count == 1);

        consumer.Gaps.Select(g => g.Reason).Should().Equal(ObservationGapReason.ColdStart);
        consumer.Observations.Single().Sequence.Should().Be(1);
        reader.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task A_cold_start_with_a_checkpoint_restores_it_and_resumes_after_it()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 2, append.Ids[^1].Id, complete: true, "{\"state\":1}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.AppendAsync(Instance, A, [Data(3)], assignedQ: 3, shareBytes: 8 * MiB);
        await using var reader = Reader(consumer, plugin);

        await PumpAsync(reader, () => consumer.Observations.Count == 1);

        plugin.Restores.Should().Equal("{\"state\":1}");
        consumer.Observations.Single().Sequence.Should().Be(3);
        consumer.Gaps.Should().BeEmpty();
        reader.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task A_trimmed_history_reports_the_trimmed_past_and_a_checkpoint_closes_it()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        await using var reader = Reader(consumer, plugin);
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await PollOnceAsync(reader, count: 1);
        reader.Position.Should().Be(open.OpenId);

        await Store.AppendAsync(Instance, A, [Data(1), Data(2), Data(3)], assignedQ: 3, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 3);
        var second = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await TrimBeforeAsync(second.OpenId);

        await PumpAsync(reader, () => consumer.Gaps.Any(g => g.Reason == ObservationGapReason.TrimmedPast));

        (await Store.CheckpointAsync(Instance, B, q: 0, second.OpenId, complete: true, "{\"state\":9}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.AppendAsync(Instance, B, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);

        await PumpAsync(reader, () => reader.Complete && consumer.Observations.Count == 1);

        plugin.Restores.Should().Equal("{\"state\":9}");
        consumer.Observations.Single().Sequence.Should().Be(1);
    }

    [Fact]
    public async Task A_restore_runs_under_the_dispatch_gate_and_empties_what_this_process_produced()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        await using var reader = Reader(consumer, plugin);
        _localSessions.Enter(Instance, A).Dispose();
        _localSessions.Produced(Instance, A).Should().BeTrue();

        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{\"state\":1}", 8 * MiB);

        var holder = await _gate.EnterAsync(Instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var polling = Task.Run(() => PollOnceAsync(reader).AsTask());
        await Task.Delay(200);
        plugin.Restores.Should().BeEmpty();

        holder.Dispose();
        await polling.WaitAsync(TimeSpan.FromSeconds(30));

        plugin.Restores.Should().Equal("{\"state\":1}");
        _localSessions.Produced(Instance, A).Should().BeFalse();
    }

    [Fact]
    public async Task An_owner_replicating_another_opt_delivers_nothing_and_reports_it()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        await Store.OpenAsync(Instance, A, null, "a-different-plugin-version", force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);

        await PumpAsync(reader, () => consumer.Gaps.Any(g => g.Reason == ObservationGapReason.NotReplicated));
        await PollOnceAsync(reader);

        consumer.Observations.Should().BeEmpty();
        reader.Availability.Should().Be(ObservationAvailability.Unavailable);
        reader.LastQ.Should().Be(2, "the chain is followed even when nothing may be applied");
    }

    [Fact]
    public async Task A_cold_start_from_a_checkpoint_the_owner_wrote_under_another_opt_delivers_nothing()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        await Store.OpenAsync(Instance, A, null, "a-different-plugin-version", force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, append.Ids[^1].Id, complete: true, "{\"state\":1}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await using var reader = Reader(consumer, plugin);

        await PumpAsync(reader, () => consumer.Gaps.Any(g => g.Reason == ObservationGapReason.NotReplicated));
        await PollOnceAsync(reader);
        await Task.Delay(200);

        plugin.Restores.Should().Equal("{\"state\":1}");
        consumer.Observations.Should().BeEmpty();
        reader.Availability.Should().Be(ObservationAvailability.Unavailable);
        reader.Complete.Should().BeFalse();
        reader.LastQ.Should().Be(2, "the chain is followed even when nothing may be applied");
    }

    [Fact]
    public async Task A_cold_start_from_a_checkpoint_the_owner_wrote_under_this_replicas_opt_keeps_delivering()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CheckpointAsync(Instance, A, q: 1, append.Ids[^1].Id, complete: true, "{\"state\":1}", 8 * MiB);
        await Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await using var reader = Reader(consumer, plugin);

        await PumpAsync(reader, () => consumer.Observations.Count == 1);

        consumer.Observations.Single().Sequence.Should().Be(2);
        consumer.Gaps.Should().BeEmpty();
        reader.Availability.Should().Be(ObservationAvailability.Replicated);
    }

    [Fact]
    public async Task A_live_local_session_suppresses_delivery_but_keeps_the_position()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        var lease = _localSessions.Enter(Instance, Guid.NewGuid());
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);

        await PumpAsync(reader, () => reader.Position == append.Ids[^1].Id);
        await Task.Delay(200);
        consumer.Observations.Should().BeEmpty();
        consumer.Gaps.Should().BeEmpty("a gap under a live local session is the owner's own state, not a hole");

        lease.Dispose();
        await Store.AppendAsync(Instance, A, [Data(3)], assignedQ: 3, shareBytes: 8 * MiB);
        await PumpAsync(reader, () => consumer.Observations.Count == 1);

        consumer.Observations.Single().Sequence.Should().Be(3);
    }

    [Fact]
    public async Task Entries_this_process_produced_are_not_delivered_but_still_advance_the_chain()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        _localSessions.Enter(Instance, A).Dispose();
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 2);
        await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, B, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);

        await PumpAsync(reader, () => consumer.Observations.Count == 1);

        consumer.Observations.Single().SessionId.Should().Be(B);
        consumer.Gaps.Select(g => g.Reason).Should().Equal(ObservationGapReason.ColdStart);
    }

    [Fact]
    public async Task A_drain_delivers_up_to_the_new_sessions_open_and_then_nothing()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 2);
        var lease = _localSessions.Enter(Instance, B);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, B, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);

        var drain = Drain(reader, open.OpenId);
        await PumpAsync(reader, () => drain.Completed.IsCompleted);
        await drain.Completed.WaitAsync(TimeSpan.FromSeconds(30));
        drain.Outcome.Should().Be(ObservationDrainOutcome.Reached);

        consumer.Observations.Select(o => (o.SessionId, o.Sequence)).Should().Equal((A, 1L), (A, 2L));
        reader.Position.Should().BeGreaterThanOrEqualTo(open.OpenId);

        reader.EndDrain();
        await Store.AppendAsync(Instance, B, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await PollOnceAsync(reader);
        await Task.Delay(200);
        consumer.Observations.Should().HaveCount(2, "a local session is live again once the drain ends");
        lease.Dispose();
    }

    [Fact]
    public async Task A_drain_and_the_window_it_ends_at_are_armed_by_one_call()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 2);
        using var lease = _localSessions.Enter(Instance, B);
        var window = _localSessions.OpenDrainWindow(Instance);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);

        _localSessions.MayDeliver(Instance).Should().BeTrue("an unbound window delivers everything the reader reads");
        var drain = reader.BeginDrain(open.OpenId, window);
        _localSessions.MayDeliver(Instance).Should()
            .BeFalse("the window is bound by the very call that arms the drain, never before it");

        await PumpAsync(reader, () => drain.Completed.IsCompleted);

        consumer.Observations.Select(o => o.Sequence).Should().Equal(1, 2);
        consumer.Gaps.Select(g => g.Reason).Should().Equal(ObservationGapReason.ColdStart);
        reader.EndDrain();
    }

    [Fact]
    public async Task A_drain_that_ends_with_deliveries_still_queued_opens_a_gap_for_them()
    {
        var consumer = new RecordingConsumer { BlockOnSequence = 1 };
        var plugin = new RecordingCheckpoints();
        var first = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2), Data(3)], assignedQ: 3, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 0, first.OpenId, complete: true, "{\"state\":1}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.CloseAsync(Instance, A, 3);
        using var lease = _localSessions.Enter(Instance, B);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader(consumer, plugin);
        var drain = Drain(reader, open.OpenId);

        await PollOnceAsync(reader);
        await consumer.Blocking.WaitAsync(Deadline);
        reader.Complete.Should().BeTrue("everything read so far is accounted for");

        reader.EndDrain();
        consumer.Release();
        await PollOnceAsync(reader);

        drain.Outcome.Should().Be(ObservationDrainOutcome.Released);
        consumer.Observations.Count.Should().BeLessThan(3, "what the drain had queued never reached the plugin");
        reader.Complete.Should().BeFalse("this replica dropped observations it had read and owed the plugin");
    }

    [Fact]
    public async Task A_reader_disposed_while_a_drain_runs_ends_it_as_released()
    {
        var consumer = new RecordingConsumer();
        var reader = Reader(consumer);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 1);
        using var lease = _localSessions.Enter(Instance, B);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);

        var drain = Drain(reader, open.OpenId);
        await reader.DisposeAsync();

        await drain.Completed.WaitAsync(Deadline);
        drain.Outcome.Should().Be(ObservationDrainOutcome.Released, "a reader that is gone never reached the marker");
        reader.Position.Should().BeLessThan(open.OpenId);
    }

    [Fact]
    public async Task An_owner_that_holds_a_session_and_never_opens_is_reported_as_not_replicating()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        Presence(Guid.NewGuid());

        await PollOnceAsync(reader);
        consumer.Gaps.Select(g => g.Reason).Should().Equal(ObservationGapReason.ColdStart);

        _time.Advance(TimeSpan.FromSeconds(11));
        await PollOnceAsync(reader);

        consumer.Gaps.Select(g => g.Reason).Should().Equal(ObservationGapReason.ColdStart, ObservationGapReason.NotReplicated);
        reader.Availability.Should().Be(ObservationAvailability.Unavailable);

        _time.Advance(TimeSpan.FromSeconds(11));
        await PollOnceAsync(reader);
        consumer.Gaps.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_owner_that_opens_within_the_grace_is_never_reported_as_not_replicating()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        Presence(A);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);

        await PollOnceAsync(reader);
        _time.Advance(TimeSpan.FromSeconds(30));
        await PollOnceAsync(reader);

        consumer.Gaps.Select(g => g.Reason).Should().Equal(ObservationGapReason.ColdStart);
        reader.Availability.Should().Be(ObservationAvailability.Replicated);
    }

    [Fact]
    public async Task A_position_redis_no_longer_holds_rewinds_and_reports_a_restart()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await PumpAsync(reader, () => consumer.Observations.Count == 1);

        await Db.KeyDeleteAsync(ObservationKeys.All(Instance));
        await PollOnceAsync(reader);

        consumer.Gaps.Select(g => g.Reason).Should().Contain(ObservationGapReason.RedisRestarted);
        reader.Position.Should().Be(open.OpenId);

        await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, B, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await PumpAsync(reader, () => consumer.Observations.Count == 2);
        consumer.Observations[^1].SessionId.Should().Be(B);
        consumer.Gaps.Count(g => g.Reason == ObservationGapReason.RedisRestarted).Should().Be(1);
    }

    [Fact]
    public async Task A_frame_the_plugin_failed_to_apply_holes_this_replicas_view_until_a_checkpoint_covering_it_is_restored()
    {
        var consumer = new RecordingConsumer { ThrowOnSequence = 2 };
        var plugin = new RecordingCheckpoints();
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        (await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{\"state\":0}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await using var reader = Reader(consumer, plugin);
        await PumpAsync(reader, () => reader.Complete);
        var appended = await Store.AppendAsync(Instance, A, [Data(1), Data(2), Data(3)], assignedQ: 3, shareBytes: 8 * MiB);

        await PumpAsync(reader, () => consumer.Seen.Count == 3 && !reader.Complete);

        consumer.Observations.Select(o => o.Sequence).Should().Equal([1L, 3L], "reading carries on past the frame");
        reader.Status.Complete.Should().BeFalse("the plugin's state lacks a frame the chain holds");
        reader.OpenGapReason.Should().Be(ObservationGapReason.ObserverFailed);
        consumer.Gaps.Select(g => g.Reason).Should().Contain(ObservationGapReason.ObserverFailed);
        _probe.Seen(ObservationMetrics.GapsTotal).Select(m => m.Tag("reason")).Should().Contain("observer-failed");
        _probe.Collect();
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should().ContainSingle(m =>
            m.Tag("side") == ObservationMetrics.ReplicaSide && m.Value == 1);

        (await Store.CheckpointAsync(Instance, A, q: 3, appended.Ids[^1].Id, complete: true, "{\"state\":3}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await PumpAsync(reader, () => reader.Complete);

        plugin.Restores[^1].Should().Be("{\"state\":3}", "only a checkpoint holding the frame closes the hole");
    }

    [Fact]
    public async Task A_plugin_that_throws_on_restore_leaves_the_gap_open_and_keeps_reading()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints { Throws = true };
        await using var reader = Reader(consumer, plugin);
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{\"state\":1}", 8 * MiB);

        await PollOnceAsync(reader);
        await PollOnceAsync(reader);
        await PollOnceAsync(reader);

        plugin.Attempts.Should().Be(1);
        reader.OpenGapReason.Should().Be(ObservationGapReason.ColdStart);
        reader.Complete.Should().BeFalse();

        _time.Advance(TimeSpan.FromSeconds(21));
        await PollOnceAsync(reader);
        plugin.Attempts.Should().Be(2);

        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await PumpAsync(reader, () => consumer.Observations.Count == 1);
    }

    [Fact]
    public async Task A_restore_the_plugin_does_not_finish_within_the_drain_timeout_fails_without_holding_the_poll()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints { Blocks = true };
        await using var reader = Reader(consumer, plugin, drainTimeoutSeconds: 1);
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{\"state\":1}", 8 * MiB);

        await PollOnceAsync(reader).AsTask().WaitAsync(Deadline);

        plugin.Attempts.Should().Be(1);
        plugin.Restores.Should().BeEmpty();
        reader.OpenGapReason.Should().Be(ObservationGapReason.ColdStart);

        _time.Advance(TimeSpan.FromMinutes(1));
        await PollOnceAsync(reader).AsTask().WaitAsync(Deadline);
        plugin.Attempts.Should().Be(1, "a restore the plugin is still running is not joined by a second one");

        plugin.Release();
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await PumpAsync(reader, () => consumer.Observations.Count == 1);
    }

    [Fact]
    public async Task A_gap_with_no_checkpoint_hints_the_owner_to_publish_one()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer, new RecordingCheckpoints());
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);

        await PollOnceAsync(reader);

        var hint = await Db.HashGetAsync(ObservationKeys.Cur(Instance), "ckptReq");
        hint.IsNull.Should().BeFalse("a cold start with nothing to restore asks the owner for a checkpoint");
    }

    [Fact]
    public async Task A_gap_on_a_plugin_that_cannot_restore_never_asks_the_owner_for_a_checkpoint()
    {
        var consumer = new RecordingConsumer();
        await using var reader = Reader(consumer);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);

        await PollOnceAsync(reader);
        _time.Advance(TimeSpan.FromSeconds(30));
        await PollOnceAsync(reader);

        ((string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "ckptReq")).Should().BeNull();
        consumer.Gaps.Select(g => g.Reason).Should().Equal(ObservationGapReason.ColdStart);
        reader.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task A_checkpoint_that_appears_inside_the_hint_interval_waits_for_the_next_one()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        await using var reader = Reader(consumer, plugin);
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await PollOnceAsync(reader);

        await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{\"state\":1}", 8 * MiB);
        await PollOnceAsync(reader);
        await PollOnceAsync(reader);

        plugin.Attempts.Should().Be(0, "a gap costs one checkpoint read per hint interval, not one per poll");

        _time.Advance(TimeSpan.FromSeconds(11));
        await PollOnceAsync(reader);

        plugin.Restores.Should().Equal("{\"state\":1}");
        reader.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task A_checkpoint_hint_is_not_rewritten_inside_its_interval()
    {
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);

        (await Store.RequestCheckpointAsync(Instance, TimeSpan.FromSeconds(10))).Should().BeTrue();
        var first = (string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "ckptReq");

        (await Store.RequestCheckpointAsync(Instance, TimeSpan.FromSeconds(10))).Should().BeFalse();
        ((string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "ckptReq")).Should().Be(first);

        (await Store.RequestCheckpointAsync(Instance, TimeSpan.Zero)).Should().BeTrue();
    }

    [Fact]
    public async Task A_checkpoint_hint_for_an_instance_with_no_cursor_writes_nothing()
    {
        (await Store.RequestCheckpointAsync(Instance, TimeSpan.FromSeconds(10))).Should().BeFalse();

        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeFalse();
    }

    [Fact]
    public async Task A_cold_start_under_a_live_local_session_takes_the_checkpoints_place_without_restoring_it()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        using var lease = _localSessions.Enter(Instance, A);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, append.Ids[^1].Id, complete: true, "{\"state\":1}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await using var reader = Reader(consumer, plugin);

        await PollOnceAsync(reader);
        await Task.Delay(200);

        plugin.Attempts.Should().Be(0);
        consumer.Observations.Should().BeEmpty();
        consumer.Gaps.Should().BeEmpty();
        _localSessions.Produced(Instance, A).Should().BeTrue("what this process produced stays its own");
        reader.Position.Should().Be(append.Ids[^1].Id, "the reader stands where the checkpoint resumes");
    }

    [Fact]
    public async Task A_new_owners_open_window_never_lets_a_poll_restore_while_an_older_local_loop_still_dispatches()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        var older = _localSessions.Enter(Instance, A);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, append.Ids[0].Id, complete: true, "{\"state\":1}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await using var reader = Reader(consumer, plugin);
        await PollOnceAsync(reader);
        plugin.Restores.Should().BeEmpty("a cold start under a live session takes the checkpoint's place without restoring");

        using var window = _localSessions.OpenDrainWindow(Instance, B);
        using var newer = _localSessions.Enter(Instance, B);
        await PollOnceAsync(reader);

        plugin.Restores.Should().BeEmpty("rolling the state back under a loop that is still ingesting loses what it applies");
        _localSessions.Produced(Instance, A).Should().BeTrue();

        older.Dispose();
        await PollOnceAsync(reader);

        plugin.Restores.Should().Equal(["{\"state\":1}"], "the new owner alone has dispatched nothing a restore could undo");
        _localSessions.Produced(Instance, B).Should().BeTrue();
        _localSessions.Produced(Instance, A).Should().BeFalse();
    }

    [Fact]
    public async Task A_handover_released_while_a_restore_waits_for_the_gate_stops_the_restore()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        (await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{\"state\":1}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        var window = _localSessions.OpenDrainWindow(Instance, B);
        using var newer = _localSessions.Enter(Instance, B);
        await using var reader = Reader(consumer, plugin);
        _localSessions.MayRestore(Instance).Should().BeTrue("the new owner's unbound window holds its frames back");

        var holder = await _gate.EnterAsync(Instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var polling = Task.Run(() => PollOnceAsync(reader).AsTask());
        await EventuallyAsync(() => _gate.Waiting == 1, "the restore is waiting for the gate");

        window.Dispose();
        holder.Dispose();
        await polling.WaitAsync(Deadline);

        plugin.Attempts.Should().Be(0, "rolling the state back now would drop what the flush just applied");
        _localSessions.Produced(Instance, B).Should().BeTrue("what the new owner produced stays its own");
    }

    [Fact]
    public async Task A_drain_whose_window_was_released_early_no_longer_lets_a_poll_restore()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, append.Ids[0].Id, complete: true, "{\"state\":1}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.CloseAsync(Instance, A, 2);

        var window = _localSessions.OpenDrainWindow(Instance, B);
        using var live = _localSessions.Enter(Instance, B);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader(consumer, plugin);
        reader.BeginDrain(open.OpenId, window);

        window.Dispose();
        await PollOnceAsync(reader);

        plugin.Restores.Should().BeEmpty("the released buffer is dispatching into the state a restore would replace");
        _localSessions.Produced(Instance, B).Should().BeTrue("what the new owner produced stays its own");
        reader.Status.OpenGapReason.Should().Be(ObservationGapReason.ColdStart,
            "a reader that may not restore says so rather than calling its view whole");
    }

    [Fact]
    public async Task A_drain_whose_window_was_released_early_delivers_nothing_more_to_the_plugin()
    {
        var consumer = new RecordingConsumer();
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 2);

        var window = _localSessions.OpenDrainWindow(Instance, B);
        using var live = _localSessions.Enter(Instance, B);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader(consumer);
        reader.BeginDrain(open.OpenId, window);

        window.Dispose();
        await PollOnceAsync(reader);
        await PollOnceAsync(reader);

        consumer.Observations.Should().BeEmpty("a released drain is no licence to keep delivering under a live session");
        reader.Position.Should().BeGreaterThanOrEqualTo(open.OpenId, "the reader still advances past the marker it drained to");
    }

    [Fact]
    public async Task The_cold_start_a_drain_asks_for_still_restores_under_the_session_it_drains_for()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, append.Ids[0].Id, complete: true, "{\"state\":1}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.CloseAsync(Instance, A, 2);
        using var lease = _localSessions.Enter(Instance, B);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader(consumer, plugin);

        var drain = Drain(reader, open.OpenId);
        await PumpAsync(reader, () => drain.Completed.IsCompleted);
        await drain.Completed.WaitAsync(Deadline);

        plugin.Restores.Should().Equal("{\"state\":1}");
        consumer.Observations.Select(o => o.Sequence).Should().Equal(2);
        reader.EndDrain();
    }

    [Fact]
    public async Task A_drain_never_waits_out_the_hint_interval_for_the_checkpoint_that_closes_its_gap()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        await using var reader = Reader(consumer, plugin);
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await PollOnceAsync(reader);
        (await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{\"state\":1}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await PollOnceAsync(reader);
        plugin.Attempts.Should().Be(0, "the checkpoint came inside the interval the cold start's hint set");

        using var lease = _localSessions.Enter(Instance, B);
        var second = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        Drain(reader, second.OpenId);
        await PollOnceAsync(reader);

        plugin.Restores.Should().Equal("{\"state\":1}");
        reader.EndDrain();
    }

    [Fact]
    public async Task A_cold_start_onto_a_checkpoint_its_owner_could_not_vouch_for_keeps_asking_for_a_better_one()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        (await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: false, "{\"state\":1}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await using var reader = Reader(consumer, plugin);

        await PollOnceAsync(reader);

        plugin.Restores.Should().Equal("{\"state\":1}");
        reader.Complete.Should().BeFalse();
        reader.OpenGapReason.Should().Be(ObservationGapReason.ColdStart);
        consumer.Gaps.Select(g => g.Reason).Should().Equal(ObservationGapReason.ColdStart);
        ((string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "ckptReq")).Should()
            .NotBeNull("an incomplete start is a hole only a later checkpoint fills");
    }

    [Fact]
    public async Task An_incomplete_checkpoint_the_owner_publishes_again_unchanged_is_not_restored_again()
    {
        var consumer = new RecordingConsumer();
        var plugin = new RecordingCheckpoints();
        var open = await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: false, "{\"state\":1}", 8 * MiB);
        await using var reader = Reader(consumer, plugin);
        await PollOnceAsync(reader);

        for (var round = 0; round < 6; round++)
        {
            _time.Advance(TimeSpan.FromSeconds(11));
            await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: false, "{\"state\":1}", 8 * MiB);
            await PollOnceAsync(reader);
        }

        plugin.Restores.Should().ContainSingle("a checkpoint at the same position adds nothing to the one restored");
        consumer.Gaps.Should().ContainSingle();

        await Store.CheckpointAsync(Instance, A, q: 0, open.OpenId, complete: true, "{\"state\":2}", 8 * MiB);
        _time.Advance(ObservationInstanceReader.MaxHintInterval);
        await PollOnceAsync(reader);

        plugin.Restores.Should().Equal("{\"state\":1}", "{\"state\":2}");
        reader.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task A_restart_whose_checkpoint_names_an_older_session_hands_nothing_to_the_plugin_twice()
    {
        var journal = new Journal();
        var consumer = new RecordingConsumer { Journal = journal };
        var plugin = new RecordingCheckpoints { Journal = journal };
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 2, append.Ids[^1].Id, complete: true, "{\"state\":2}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.CloseAsync(Instance, A, 2);
        await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, B, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await using var reader = Reader(consumer, plugin);

        await PumpAsync(reader, () => consumer.Observations.Count == 2);
        await Db.KeyDeleteAsync(ObservationKeys.Cur(Instance));
        await PumpAsync(reader, () => consumer.Gaps.Any(g => g.Reason == ObservationGapReason.RedisRestarted));
        await PumpAsync(reader, () => consumer.Observations.Count > 2);

        plugin.Restores.Should().HaveCount(2, "a checkpoint of another session may only be taken whole");
        journal.Runs.Should().NotBeEmpty().And.OnlyContain(run => run.Distinct().Count() == run.Count);
    }

    [Fact]
    public async Task A_delivery_taken_before_a_restore_never_lands_on_top_of_it()
    {
        var journal = new Journal();
        var consumer = new RecordingConsumer { BlockOnSequence = 1, Journal = journal };
        var plugin = new RecordingCheckpoints { Blocks = true, Journal = journal };
        await using var reader = Reader(consumer, plugin);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var append = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);

        await PollOnceAsync(reader);
        await consumer.Blocking.WaitAsync(Deadline);
        await EventuallyAsync(() => reader.QueuedCount == 1, "the second entry waits behind the first");

        (await Store.CheckpointAsync(Instance, A, q: 2, append.Ids[^1].Id, complete: true, "{\"state\":2}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        _time.Advance(TimeSpan.FromSeconds(11));
        var restoring = Task.Run(() => PollOnceAsync(reader).AsTask());
        await EventuallyAsync(() => _gate.Waiting == 1, "the restore is waiting for the gate the delivery holds");

        consumer.Release();
        await plugin.Entered.WaitAsync(Deadline);
        await EventuallyAsync(() => reader.QueuedCount == 0, "the dispatcher holds the entry the restore drops");
        plugin.Release();
        await restoring.WaitAsync(Deadline);

        await Store.AppendAsync(Instance, A, [Data(3)], assignedQ: 3, shareBytes: 8 * MiB);
        await PumpAsync(reader, () => consumer.Seen.Contains(3L));

        journal.Runs[^1].Should().NotContain($"{A:N}:1").And.NotContain($"{A:N}:2", "the restored state already holds them");
    }

    [Fact]
    public async Task A_poll_that_finishes_after_the_reader_was_disposed_leaves_nothing_in_the_incomplete_gauge()
    {
        var consumer = new RecordingConsumer();
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var reader = Reader(consumer);
        await PollOnceAsync(reader);
        _probe.Collect();
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should().ContainSingle(m => m.Tag("side") == ObservationMetrics.ReplicaSide);

        await reader.DisposeAsync();
        await PollOnceAsync(reader);

        _probe.Collect(fresh: true);
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should().NotContain(m => m.Tag("side") == ObservationMetrics.ReplicaSide,
            "a reader that is gone reports nothing, or its entry would stand forever");
    }

    [Fact]
    public async Task A_reader_that_may_not_restore_leaves_the_replica_side_gauge_to_the_owner()
    {
        var consumer = new RecordingConsumer();
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await using var reader = Reader(consumer);
        await PollOnceAsync(reader);
        _probe.Collect();
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should()
            .ContainSingle(m => m.Tag("side") == ObservationMetrics.ReplicaSide && m.Value == 1);

        using var live = _localSessions.Enter(Instance, B);
        await PollOnceAsync(reader);

        _probe.Collect(fresh: true);
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should()
            .ContainSingle(m => m.Tag("side") == ObservationMetrics.ReplicaSide && m.Value == 0,
                "the series reads 0 rather than vanishing, or a replica that heals looks the same as one nobody measures");
    }

    [Fact]
    public async Task A_reader_reports_its_own_hole_again_once_this_process_gives_the_session_up()
    {
        var consumer = new RecordingConsumer();
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await using var reader = Reader(consumer);
        var live = _localSessions.Enter(Instance, B);
        await PollOnceAsync(reader);
        _probe.Collect();
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should()
            .ContainSingle(m => m.Tag("side") == ObservationMetrics.ReplicaSide && m.Value == 0);

        live.Dispose();
        await PollOnceAsync(reader);

        _probe.Collect(fresh: true);
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should()
            .ContainSingle(m => m.Tag("side") == ObservationMetrics.ReplicaSide && m.Value == 1,
                "standing down while the session is held here must not silence the hole once it is gone");
    }

    [Fact]
    public async Task A_draining_reader_reports_the_hole_it_finds_although_a_session_is_live_here()
    {
        var consumer = new RecordingConsumer();
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await using var reader = Reader(consumer);
        using var live = _localSessions.Enter(Instance, B);
        var second = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);

        using var window = _localSessions.OpenDrainWindow(Instance, B);
        reader.BeginDrain(second.OpenId, window);
        await PollOnceAsync(reader);

        _probe.Collect(fresh: true);
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should()
            .ContainSingle(m => m.Tag("side") == ObservationMetrics.ReplicaSide && m.Value == 1,
                "a live session does not stand a draining reader down; only one that may not restore");
        reader.EndDrain();
    }

    [Fact]
    public async Task A_reader_whose_plugin_never_returns_still_stops_and_gives_its_budget_back()
    {
        var consumer = new RecordingConsumer { BlockOnSequence = 1 };
        var budget = new ObservationProcessBudget(8 * MiB);
        var reader = Reader(consumer, budget: budget, drainTimeoutSeconds: 1);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2), Data(3)], assignedQ: 3, shareBytes: 8 * MiB);

        await PumpAsync(reader, () => consumer.Seen.Count == 1);
        await consumer.Blocking.WaitAsync(Deadline);
        budget.UsedBytes.Should().BePositive("what is queued is charged to the process");

        await reader.DisposeAsync().AsTask().WaitAsync(Deadline);

        budget.UsedBytes.Should().Be(0, "a plugin that never returns must not keep the process's queue budget");
        consumer.Release();
    }

    private WorkloadObservationView View(ObservationInstanceReader reader)
    {
        var readers = Substitute.For<IObservationReaderViews>();
        readers.Find(Instance).Returns(_ => new ObservationReaderView(reader.Status, reader.CurrentSession, reader.LastQ, reader.Applied,
            reader.ObserverHolePending));
        var repository = Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>();
        repository.ListByPluginInstanceAsync(Plugin, Arg.Any<CancellationToken>()).Returns(
            Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                [WorkloadInstance.Create(Instance, Plugin, "acme.test", WorkloadId, DateTimeOffset.UnixEpoch)]));
        var sessions = Substitute.For<IWorkloadSessionRegistry>();
        sessions.GetLocalityAsync(Instance, Arg.Any<CancellationToken>()).Returns(WorkloadSessionLocality.Remote);
        var mode = ObservationReplicationTestMode.Create(true);
        return new WorkloadObservationView(Plugin, repository, new ObservationViewServices(mode, sessions,
            () => readers, Substitute.For<IObservationViewStore>(), _localSessions, _time, NullLogger.Instance));
    }

    private ObservationInstanceReader Reader(RecordingConsumer consumer, IAdapterObservationCheckpointSource? plugin = null,
        ObservationProcessBudget? budget = null, int? drainTimeoutSeconds = null)
    {
        var options = new WorkloadObservationReplicationOptions
        {
            HandoverDrainTimeoutSeconds = drainTimeoutSeconds,
        };
        _gate = new ObservationDispatchGate(Options.Create(options), TimeProvider.System,
            _probe.Metrics, NullLogger<ObservationDispatchGate>.Instance);
        var router = Substitute.For<IPluginDataFrameRouter>();
        router.ResolveObservationConsumer(Instance).Returns(consumer);
        router.ResolvePluginIncarnation(Instance).Returns(
            new Reeve.Infrastructure.Plugins.PluginIncarnation(ObservationTestPlugin.Of(consumer, plugin), 0));
        return new ObservationInstanceReader(new WorkloadInstanceRef(Instance, WorkloadId), LocalOpt, Instance, 0, plugin is not null, router, Store,
            _localSessions, _gate, new ObservationPresence(_registry, _time),
            budget ?? new ObservationProcessBudget(options.ReaderQueueProcessBytes), options,
            _time, _probe.Metrics, NullLogger.Instance);
    }

    private ObservationInstanceReader ReaderOnAnotherLoad(RecordingConsumer running, bool restorable = false)
    {
        var options = new WorkloadObservationReplicationOptions();
        _gate = new ObservationDispatchGate(Options.Create(options), TimeProvider.System,
            _probe.Metrics, NullLogger<ObservationDispatchGate>.Instance);
        var router = Substitute.For<IPluginDataFrameRouter>();
        router.ResolvePluginIncarnation(Instance).Returns(
            new Reeve.Infrastructure.Plugins.PluginIncarnation(ObservationTestPlugin.Of(running), 1));
        return new ObservationInstanceReader(new WorkloadInstanceRef(Instance, WorkloadId), LocalOpt, Instance, 0, restorable, router, Store,
            _localSessions, _gate, new ObservationPresence(_registry, _time),
            new ObservationProcessBudget(options.ReaderQueueProcessBytes), options, _time, _probe.Metrics, NullLogger.Instance);
    }

    private static bool IsInstanceId(string value) => Guid.TryParse(value, out _);

    private ObservationDrain Drain(ObservationInstanceReader reader, StreamId openId) =>
        reader.BeginDrain(openId, _localSessions.OpenDrainWindow(Instance));

    private static async Task EventuallyAsync(Func<bool> condition, string what)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!condition())
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException($"Timed out waiting until {what}.");
            await Task.Delay(20);
        }
    }

    private void Presence(Guid sessionId) =>
        _registry.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<IReadOnlyList<WorkloadSessionInfo>>(
            new List<WorkloadSessionInfo>
            {
                new(Instance, sessionId, "spec", new ProtocolRange("1", "1"), "1.0", null, DateTimeOffset.UnixEpoch,
                    DateTimeOffset.UnixEpoch),
            }));

    private async ValueTask PollOnceAsync(ObservationInstanceReader reader, int count = 100)
    {
        var batch = await Store.ReadCursorsAsync([Instance]);
        var polledAt = _time.GetTimestamp();
        await reader.PollAsync(batch.Cursors[Instance], batch.RedisTime, polledAt, count, CancellationToken.None);
    }

    private async Task PumpAsync(ObservationInstanceReader reader, Func<bool> until)
    {
        for (var round = 0; round < 400 && !until(); round++)
        {
            await PollOnceAsync(reader);
            _time.Advance(TimeSpan.FromSeconds(2));
            if (!until()) await Task.Delay(25);
        }

        until().Should().BeTrue("the reader should have reached the expected state");
    }

    private Task TrimBeforeAsync(StreamId minId) =>
        Db.ExecuteAsync("XTRIM", (string)ObservationKeys.Stream(Instance)!, "MINID", minId.ToString());

    private sealed class Journal
    {
        private readonly ConcurrentQueue<string> _items = new();

        public const string Restore = "restore";

        public void Add(string item) => _items.Enqueue(item);

        public IReadOnlyList<IReadOnlyList<string>> Runs
        {
            get
            {
                var current = new List<string>();
                var runs = new List<IReadOnlyList<string>> { current };
                foreach (var item in _items)
                {
                    if (item == Restore) runs.Add(current = []);
                    else current.Add(item);
                }

                return runs;
            }
        }
    }

    private sealed class RecordingConsumer : IAdapterObservationConsumer
    {
        private readonly ConcurrentQueue<AdapterObservation> _observations = new();
        private readonly ConcurrentQueue<AdapterObservationGap> _gaps = new();
        private readonly ConcurrentQueue<long> _seen = new();
        private readonly SemaphoreSlim _held = new(0);
        private readonly TaskCompletionSource _blocking = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long? ThrowOnSequence { get; init; }

        public long? BlockOnSequence { get; init; }

        public Journal? Journal { get; init; }

        public Task Blocking => _blocking.Task;

        public void Release() => _held.Release();

        public IReadOnlyList<AdapterObservation> Observations => _observations.ToList();
        public IReadOnlyList<AdapterObservationGap> Gaps => _gaps.ToList();
        public IReadOnlyList<long> Seen => _seen.ToList();

        public IReadOnlySet<string> ObservedDataKinds => new HashSet<string> { "k" };
        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.State;

        public async ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
        {
            _seen.Enqueue(observation.Sequence);
            if (ThrowOnSequence == observation.Sequence) throw new InvalidOperationException("the plugin blew up");
            if (BlockOnSequence == observation.Sequence)
            {
                _blocking.TrySetResult();
                await _held.WaitAsync(CancellationToken.None);
            }

            Journal?.Add($"{observation.SessionId:N}:{observation.Sequence}");
            _observations.Enqueue(observation);
        }

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
        {
            _gaps.Enqueue(gap);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingCheckpoints : IAdapterObservationCheckpointSource
    {
        private readonly ConcurrentQueue<string> _restores = new();
        private readonly SemaphoreSlim _held = new(0);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempts;

        public bool Throws { get; init; }

        public bool Blocks { get; init; }

        public Journal? Journal { get; init; }

        public Task Entered => _entered.Task;

        public void Release() => _held.Release();

        public IReadOnlyList<string> Restores => _restores.ToList();
        public int Attempts => Volatile.Read(ref _attempts);

        public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
            ValueTask.FromResult<AdapterObservationCheckpoint?>(null);

        public async ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);
            if (Throws) throw new InvalidOperationException("the plugin cannot read this checkpoint");
            _entered.TrySetResult();
            if (Blocks) await _held.WaitAsync(CancellationToken.None);
            Journal?.Add(Journal.Restore);
            _restores.Enqueue(checkpointJson);
        }
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
