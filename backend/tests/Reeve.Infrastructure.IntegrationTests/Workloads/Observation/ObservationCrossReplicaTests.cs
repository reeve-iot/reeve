using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationCrossReplicaTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private const string WorkloadId = "wl-1";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly Guid SessionA = Guid.NewGuid();
    private static readonly Guid SessionB = Guid.NewGuid();

    private static readonly ObservationOptIn Replicating =
        ObservationOptIn.From(new HashSet<string> { "k" }, ObservedTelemetry.None, "acme/adapter", "1.0.0");

    private readonly ManualTime _time = new(DateTimeOffset.Parse("2026-09-17T10:00:00Z"));
    private readonly ObservationLocalSessions _followerSessions = new(TimeProvider.System);

    [Fact]
    public async Task Everything_the_owner_assigns_reaches_the_other_replicas_plugin_in_order_and_intact()
    {
        var follower = await OtherReplicaStoreAsync();
        var consumer = new RecordingConsumer();
        await using var reader = Reader(follower, consumer);
        await using var owner = await OpenWriterAsync(SessionA);

        owner.Assign("state", "msg-1", 1_726_531_200_111, Encoding.UTF8.GetBytes("{\"v\":1}"));
        owner.Assign("matterClusterEvent", "msg-2", 1_726_531_200_222,
            Encoding.UTF8.GetBytes("{\"v\":\"z\\u017c\"}"));
        owner.Assign("k", "msg-3", 1_726_531_200_333, Encoding.UTF8.GetBytes("{\"v\":\"żółw\"}"));

        await PumpAsync(follower, reader, () => consumer.Observations.Count == 3);

        consumer.Observations.Select(o => o.Sequence).Should().Equal(1, 2, 3);
        consumer.Observations.Should().NotBeEmpty().And.OnlyContain(o => o.SessionId == SessionA);
        consumer.Observations.Should().NotBeEmpty().And.OnlyContain(o => o.Instance == new WorkloadInstanceRef(Instance, WorkloadId));
        consumer.Observations.Select(o => o.FrameKind).Should().Equal("state", "matterClusterEvent", "k");
        consumer.Observations.Select(o => o.MessageId).Should().Equal("msg-1", "msg-2", "msg-3");
        consumer.Observations.Select(o => o.ReceivedAtUtc).Should().Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(1_726_531_200_111),
            DateTimeOffset.FromUnixTimeMilliseconds(1_726_531_200_222),
            DateTimeOffset.FromUnixTimeMilliseconds(1_726_531_200_333));
        consumer.Observations.Select(o => o.PayloadJson).Should()
            .Equal("{\"v\":1}", "{\"v\":\"z\\u017c\"}", "{\"v\":\"żółw\"}");
        reader.Availability.Should().Be(ObservationAvailability.Replicated);
    }

    [Fact]
    public async Task A_follower_never_reads_a_frame_the_owner_has_not_dispatched()
    {
        var follower = await OtherReplicaStoreAsync();
        var consumer = new RecordingConsumer();
        await using var reader = Reader(follower, consumer);
        await using var owner = await OpenWriterAsync(SessionA);

        var held = owner.Writer.Assign("k", "m1", 1_726_531_200_001, Payload(1));
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))?.HighWaterQ == held,
            "the owner's cursor shows it took the frame in");

        (await Store.ReadCursorAsync(Instance))!.LastQ.Should().Be(0, "but the stream does not carry it yet");
        await PollOnceAsync(follower, reader);
        consumer.Observations.Should().BeEmpty("the stream is a record of what the owner applied");

        owner.Writer.Completed(held);

        await PumpAsync(follower, reader, () => consumer.Observations.Count == 1);
        consumer.Observations.Select(o => o.Sequence).Should().Equal(held);
        consumer.Gaps.Select(g => g.Reason).Should().AllBeEquivalentTo(ObservationGapReason.ColdStart);
    }

    [Fact]
    public async Task A_frame_the_owner_could_not_dispatch_still_reaches_a_follower()
    {
        var follower = await OtherReplicaStoreAsync();
        var consumer = new RecordingConsumer();
        await using var reader = Reader(follower, consumer);
        await using var owner = await OpenWriterAsync(SessionA);

        var lost = owner.Writer.Assign("k", "m1", 1_726_531_200_001, Payload(1));
        owner.Writer.Dropped(lost);

        await PumpAsync(follower, reader, () => consumer.Observations.Count == 1);

        consumer.Observations.Select(o => o.Sequence).Should().Equal(lost);
        consumer.Gaps.Select(g => g.Reason).Should().AllBeEquivalentTo(ObservationGapReason.ColdStart);
        owner.Writer.CheckpointPosition().Q.Should().Be(0, "though no checkpoint of this owner claims it");
    }

    [Fact]
    public async Task A_trim_under_the_followers_position_is_reported_and_the_owners_checkpoint_closes_it()
    {
        var follower = await OtherReplicaStoreAsync();
        var consumer = new RecordingConsumer();
        var plugin = new RecordingPlugin { Json = "{\"state\":42}", Complete = true };
        await using var reader = Reader(follower, consumer, plugin);
        await using var first = await OpenWriterAsync(SessionA);
        first.Assign("k", "m1", 1_726_531_200_001, Payload(1));
        first.Assign("k", "m2", 1_726_531_200_002, Payload(2));
        first.Assign("k", "m3", 1_726_531_200_003, Payload(3));
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))?.LastQ == 3, "three observations appended");

        await PollOnceAsync(follower, reader, count: 1);
        await first.Writer.CloseAsync(CancellationToken.None);
        await using var second = await OpenWriterAsync(SessionB);
        var openB = (await Store.ReadCursorAsync(Instance))!.OpenId;
        await TrimBeforeAsync(openB);

        await PumpAsync(follower, reader, () => consumer.Gaps.Any(g => g.Reason == ObservationGapReason.TrimmedPast));

        var checkpointer = Checkpointer(plugin, SessionB, second.Writer.CheckpointPosition);
        await checkpointer.CheckpointNowAsync(CancellationToken.None);
        second.Assign("k", "m4", 1_726_531_200_004, Payload(4));
        second.Assign("k", "m5", 1_726_531_200_005, Payload(5));

        await PumpAsync(follower, reader, () => reader.Complete && consumer.Observations.Count == 2);

        plugin.Restores.Should().Equal("{\"state\":42}");
        consumer.Observations.Select(o => (o.SessionId, o.Sequence)).Should().Equal((SessionB, 1L), (SessionB, 2L));
        consumer.Seen.Should().OnlyHaveUniqueItems("a checkpoint resumes the follower, it does not replay into it");
    }

    [Fact]
    public async Task A_clean_handover_between_two_owner_sessions_leaves_the_follower_without_a_gap()
    {
        var follower = await OtherReplicaStoreAsync();
        var consumer = new RecordingConsumer();
        await using var reader = Reader(follower, consumer);
        await using var first = await OpenWriterAsync(SessionA);
        first.Assign("k", "m1", 1_726_531_200_001, Payload(1));
        first.Assign("k", "m2", 1_726_531_200_002, Payload(2));

        await PumpAsync(follower, reader, () => consumer.Observations.Count == 2);

        await first.Writer.CloseAsync(CancellationToken.None);
        await using var second = await OpenWriterAsync(SessionB);
        second.Assign("k", "m3", 1_726_531_200_003, Payload(3));
        second.Assign("k", "m4", 1_726_531_200_004, Payload(4));

        await PumpAsync(follower, reader, () => consumer.Observations.Count == 4);

        consumer.Observations.Select(o => (o.SessionId, o.Sequence)).Should()
            .Equal((SessionA, 1L), (SessionA, 2L), (SessionB, 1L), (SessionB, 2L));
        consumer.Gaps.Select(g => g.Reason).Should().Equal(ObservationGapReason.ColdStart);
        reader.Availability.Should().Be(ObservationAvailability.Replicated);
    }

    [Fact]
    public async Task An_owner_session_that_replicates_nothing_leaves_the_follower_told_so_and_empty_handed()
    {
        var follower = await OtherReplicaStoreAsync();
        var consumer = new RecordingConsumer();
        await using var reader = Reader(follower, consumer);
        await using var owner = await OpenWriterAsync(SessionA, ObservationOptIn.Off);
        owner.Assign("k", "m1", 1_726_531_200_001, Payload(1));
        owner.Assign("k", "m2", 1_726_531_200_002, Payload(2));

        await PumpAsync(follower, reader, () => consumer.Gaps.Any(g => g.Reason == ObservationGapReason.NotReplicated));
        await PollOnceAsync(follower, reader);

        consumer.Observations.Should().BeEmpty();
        reader.Availability.Should().Be(ObservationAvailability.Unavailable);
        reader.Complete.Should().BeFalse();
    }

    private static byte[] Payload(int n) => Encoding.UTF8.GetBytes($"{{\"v\":{n}}}");

    private ObservationInstanceReader Reader(RedisObservationStore follower, RecordingConsumer consumer,
        IAdapterObservationCheckpointSource? plugin = null)
    {
        var options = Tuned();
        var gate = new ObservationDispatchGate(Options.Create(options), TimeProvider.System,
            ObservationTestTelemetry.Metrics(), NullLogger<ObservationDispatchGate>.Instance);
        var router = Substitute.For<IPluginDataFrameRouter>();
        router.ResolveObservationConsumer(Instance).Returns(consumer);
        router.ResolvePluginIncarnation(Instance).Returns(
            new Reeve.Infrastructure.Plugins.PluginIncarnation(ObservationTestPlugin.Of(consumer, plugin), 0));
        return new ObservationInstanceReader(new WorkloadInstanceRef(Instance, WorkloadId), Replicating.Opt, Instance, 0, plugin is not null, router,
            follower, _followerSessions, gate, new ObservationPresence(Substitute.For<IWorkloadSessionRegistry>(), TimeProvider.System),
            new ObservationProcessBudget(options.ReaderQueueProcessBytes), options, _time, ObservationTestTelemetry.Metrics(), NullLogger.Instance);
    }

    private ObservationCheckpointer Checkpointer(RecordingPlugin plugin, Guid sessionId,
        Func<(long Q, StreamId? ResumeId)> position)
    {
        var options = Tuned();
        var gate = new ObservationDispatchGate(Options.Create(options), TimeProvider.System,
            ObservationTestTelemetry.Metrics(), NullLogger<ObservationDispatchGate>.Instance);
        var resolver = Substitute.For<IObservationOptInResolver>();
        resolver.ResolveCheckpointsAsync(Instance, Arg.Any<CancellationToken>()).Returns(
            new ValueTask<ObservationCheckpointTarget?>(
                new ObservationCheckpointTarget(new WorkloadInstanceRef(Instance, WorkloadId), Instance, 0, plugin)));
        return new ObservationCheckpointer(new WorkloadInstanceRef(Instance, WorkloadId), sessionId,
            new ObservationCheckpointTarget(new WorkloadInstanceRef(Instance, WorkloadId), Instance, 0, plugin), resolver, position,
            Store, Shares(options), gate, options, _time, ObservationTestTelemetry.Metrics(), NullLogger.Instance);
    }

    private async Task<WriterHandle> OpenWriterAsync(Guid sessionId, ObservationOptIn? optIn = null)
    {
        var options = Tuned();
        var writer = new ObservationSessionWriter(Instance, ObservationTestTelemetry.Workload, sessionId, optIn ?? Replicating, Store, Shares(options),
            new ObservationWriteQueue(options.WriterQueueBytes, new ObservationProcessBudget(options.WriterQueueProcessBytes)),
            options, _ => Task.FromResult(true), _ => Task.CompletedTask, TimeProvider.System,
            TimeProvider.System.GetTimestamp(), null, NoObservationAppendHints.Instance, ObservationTestTelemetry.Metrics(), NullLogger.Instance);
        var handle = new WriterHandle(writer);
        await writer.WaitForStateAsync(ObservationWriterState.Open, CancellationToken.None).WaitAsync(Deadline);
        return handle;
    }

    private static ObservationShareProvider Shares(WorkloadObservationReplicationOptions options) =>
        new(_ => Task.FromResult(1L), Options.Create(options), TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLogger<ObservationShareProvider>.Instance);

    private static WorkloadObservationReplicationOptions Tuned() => new()
    {
        TotalBudgetBytes = 64 * MiB,
        PerStreamBudgetBytes = 64 * MiB,
        BatchIntervalMilliseconds = 5,
        HeartbeatIntervalMilliseconds = 50,
        OpenRetryMilliseconds = 20,
        HandoverGraceMilliseconds = 300,
        CloseFlushMilliseconds = 2_000,
    };

    private async ValueTask PollOnceAsync(RedisObservationStore follower, ObservationInstanceReader reader, int count = 100)
    {
        var batch = await follower.ReadCursorsAsync([Instance]);
        var polledAt = _time.GetTimestamp();
        await reader.PollAsync(batch.Cursors[Instance], batch.RedisTime, polledAt, count, CancellationToken.None);
    }

    private async Task PumpAsync(RedisObservationStore follower, ObservationInstanceReader reader, Func<bool> until)
    {
        for (var round = 0; round < 400 && !until(); round++)
        {
            await PollOnceAsync(follower, reader);
            _time.Advance(TimeSpan.FromSeconds(2));
            if (!until()) await Task.Delay(25);
        }

        until().Should().BeTrue("the follower should have reached the expected state");
    }

    private Task TrimBeforeAsync(StreamId minId) =>
        Db.ExecuteAsync("XTRIM", (string)ObservationKeys.Stream(Instance)!, "MINID", minId.ToString());

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!await condition())
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException($"Timed out waiting until {what}.");
            await Task.Delay(20);
        }
    }

    private sealed class WriterHandle : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public WriterHandle(ObservationSessionWriter writer)
        {
            Writer = writer;
            _ = writer.RunAsync(_stopping.Token);
        }

        public ObservationSessionWriter Writer { get; }

        public long Assign(string kind, string messageId, long receivedAtMs, byte[] payload)
        {
            var q = Writer.Assign(kind, messageId, receivedAtMs, payload);
            Writer.Completed(q);
            return q;
        }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            await Writer.DisposeAsync();
            _stopping.Dispose();
        }
    }

    private sealed class RecordingConsumer : IAdapterObservationConsumer
    {
        private readonly ConcurrentQueue<AdapterObservation> _observations = new();
        private readonly ConcurrentQueue<AdapterObservationGap> _gaps = new();
        private readonly ConcurrentQueue<string> _seen = new();

        public IReadOnlyList<AdapterObservation> Observations => _observations.ToList();
        public IReadOnlyList<AdapterObservationGap> Gaps => _gaps.ToList();
        public IReadOnlyList<string> Seen => _seen.ToList();

        public IReadOnlySet<string> ObservedDataKinds => new HashSet<string> { "k" };
        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.State;

        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
        {
            _seen.Enqueue($"{observation.SessionId:N}:{observation.Sequence}");
            _observations.Enqueue(observation);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
        {
            _gaps.Enqueue(gap);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingPlugin : IAdapterObservationCheckpointSource
    {
        private readonly ConcurrentQueue<string> _restores = new();

        public string Json { get; init; } = "{}";
        public bool Complete { get; init; }

        public IReadOnlyList<string> Restores => _restores.ToList();

        public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
            ValueTask.FromResult<AdapterObservationCheckpoint?>(new AdapterObservationCheckpoint(Json, Complete));

        public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct)
        {
            _restores.Enqueue(checkpointJson);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
