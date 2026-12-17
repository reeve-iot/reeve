using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationHandoverDrainTests
{
    private const string WorkloadId = "wl-1";
    private const string LocalOpt = "local-opt";
    private const string CheckpointText = "{\"state\":1}";
    private static readonly Guid Plugin = Guid.NewGuid();
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly Guid FirstSession = Guid.NewGuid();
    private static readonly Guid SecondSession = Guid.NewGuid();

    [Fact]
    public async Task A_handover_whose_plugin_threw_on_the_last_drained_frame_reports_an_incomplete_prior_chain()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.Hold(3, fail: true);
        var open = rig.AddDrainedFramesAndTheOpen();

        var handover = rig.Handover(open);
        var running = handover.RunAsync(CancellationToken.None);
        await rig.PollsAsync(1);
        await rig.Consumer.StartedAsync(3);
        rig.Reader.Status.Complete.Should().BeTrue("the last status was published before the plugin threw");
        rig.Consumer.Release();
        await running.GuardedAsync("the handover to end");

        handover.OwnerComplete.Should().BeFalse("the plugin threw on a frame of the drain");
    }

    [Fact]
    public async Task A_handover_whose_drain_the_plugin_applied_whole_reports_a_complete_prior_chain_after_one_more_poll()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        var open = rig.AddDrainedFramesAndTheOpen();

        var handover = rig.Handover(open);
        await handover.RunAsync(CancellationToken.None).GuardedAsync("the handover to end");

        handover.OwnerComplete.Should().BeTrue();
        rig.Polls.Should().Be(1 + 2, "the start, the poll that read the drained frames and the one that judged the drain");
    }

    [Fact]
    public async Task A_handover_whose_closing_poll_did_not_run_through_reports_an_incomplete_prior_chain()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        var open = rig.AddDrainedFramesAndTheOpen();
        rig.Readers.FailPoll(1 + 2);

        var handover = rig.Handover(open);
        await handover.RunAsync(CancellationToken.None).GuardedAsync("the handover to end");

        handover.OwnerComplete.Should().BeFalse("no status was published after the drain's last delivery");
    }

    [Fact]
    public async Task A_failure_of_the_plugin_on_the_last_drained_frame_survives_the_end_of_the_drain()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.Hold(3, fail: true);
        var open = rig.AddDrainedFramesAndTheOpen();
        var drain = rig.Reader.BeginDrain(open, rig.LocalSessions.OpenDrainWindow(Instance, SecondSession));
        await rig.PollAsync();
        await rig.Consumer.StartedAsync(3);
        rig.Consumer.Release();
        await drain.Completed.GuardedAsync("the drain to complete");

        rig.Reader.EndDrain();
        await rig.PollAsync();

        rig.Reader.Status.Complete.Should().BeFalse("the plugin threw on a frame of the drain");
        rig.Reader.Status.OpenGapReason.Should().Be(ObservationGapReason.ObserverFailed);
    }

    [Fact]
    public async Task A_status_published_after_a_drain_ended_with_frames_stranded_is_incomplete_before_and_after_the_dropped_delivery_ends_and_the_next_round_opens_the_overflow_gap()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        rig.Consumer.Hold(2, fail: false);
        var open = rig.AddDrainedFramesAndTheOpen();
        rig.Reader.BeginDrain(open, rig.LocalSessions.OpenDrainWindow(Instance, SecondSession));
        await rig.PollAsync();
        await rig.Consumer.StartedAsync(2);

        rig.Reader.EndDrain();
        await rig.Reader.ApplyReadAsync([], 100, CancellationToken.None).AsTask().GuardedAsync("the read to be applied");
        rig.Reader.Status.Complete.Should().BeFalse("frames were dropped and no round has folded the loss yet");

        rig.Consumer.Release();
        await rig.Consumer.EndedAsync(2);
        await Spin.UntilAsync(() => rig.Reader.Applied == new ObservationPosition(SecondSession, 0),
            because: "the delivery in flight ended and the queue is idle");
        await rig.Reader.ApplyReadAsync([], 100, CancellationToken.None).AsTask().GuardedAsync("the read to be applied");

        rig.Reader.Status.Applied.Should().Be(new ObservationPosition(SecondSession, 0));
        rig.Reader.Status.Complete.Should().BeFalse("the position includes frames the plugin never got");
        await rig.PollAsync();
        rig.Reader.Status.OpenGapReason.Should().Be(ObservationGapReason.ReaderOverflow);
        rig.Reader.Status.Complete.Should().BeFalse();
    }

    public static TheoryData<Exception, LogLevel> PluginFailures() => new()
    {
        { new PoolFailures().PoolNotRunning("pool"), LogLevel.Warning },
        { new InvalidOperationException("The plugin cannot apply this frame."), LogLevel.Error },
    };

    [Theory]
    [MemberData(nameof(PluginFailures))]
    public async Task A_plugin_failure_while_applying_an_observation_is_logged_at_Warning_only_when_its_pool_has_no_host(
        Exception failure, LogLevel expected)
    {
        var logger = new RecordingLogger<ObservationInstanceReader>();
        await using var rig = new Rig(logger);
        await rig.StartAsync();
        rig.Consumer.Hold(3, failure);
        var open = rig.AddDrainedFramesAndTheOpen();
        var drain = rig.Reader.BeginDrain(open, rig.LocalSessions.OpenDrainWindow(Instance, SecondSession));
        await rig.PollAsync();
        await rig.Consumer.StartedAsync(3);
        rig.Consumer.Release();
        await drain.Completed.GuardedAsync("the drain to complete");

        logger.Entries.Should().ContainSingle(e => e.Message.Contains("while applying a replicated observation"))
            .Which.Level.Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(PluginFailures))]
    public async Task A_plugin_failure_while_restoring_a_checkpoint_is_logged_at_Warning_only_when_its_pool_has_no_host(
        Exception failure, LogLevel expected)
    {
        var logger = new RecordingLogger<ObservationInstanceReader>();
        await using var rig = new Rig(logger, failure);

        await rig.StartAsync();

        logger.Entries.Should().ContainSingle(e => e.Message.Contains("failed to restore an observation checkpoint"))
            .Which.Level.Should().Be(expected);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ObservationMetrics _metrics = ObservationTestTelemetry.Metrics();
        private readonly WorkloadObservationReplicationOptions _options = new();
        private long _next = 20;
        private int _polls;
        private int _published;

        public Rig(ILogger? logger = null, Exception? restoreFailure = null)
        {
            Consumer = new HeldConsumer();
            var checkpoints = Substitute.For<IAdapterObservationCheckpointSource>();
            if (restoreFailure is not null)
                checkpoints.When(c => c.RestoreCheckpointAsync(Arg.Any<WorkloadInstanceRef>(), Arg.Any<string>(), Arg.Any<CancellationToken>()))
                    .Do(_ => throw restoreFailure);
            var router = Substitute.For<IPluginDataFrameRouter>();
            router.ResolvePluginIncarnation(Plugin).Returns(
                new PluginIncarnation(ObservationTestPlugin.Of(Consumer, checkpoints), 1));
            LocalSessions = new ObservationLocalSessions(Time);
            Gate = new ObservationDispatchGate(Options.Create(_options), Time, _metrics,
                NullLogger<ObservationDispatchGate>.Instance);
            Budget = new ObservationProcessBudget(_options.ReaderQueueProcessBytes);
            Reader = new ObservationInstanceReader(
                new WorkloadInstanceRef(Instance, WorkloadId),
                LocalOpt,
                Plugin,
                1,
                true,
                router,
                new RedisObservationStore(Multiplexer(), _metrics, NullLogger<RedisObservationStore>.Instance),
                LocalSessions,
                Gate,
                new ObservationPresence(Substitute.For<IWorkloadSessionRegistry>(), Time),
                Budget,
                _options,
                Time,
                _metrics,
                logger ?? NullLogger.Instance);
            Script = new EntryScript();
            Readers = new ScriptedReaders(this);
        }

        public ObservedTimeProvider Time { get; } = new();

        public HeldConsumer Consumer { get; }

        public ObservationLocalSessions LocalSessions { get; }

        public ObservationDispatchGate Gate { get; }

        public ObservationProcessBudget Budget { get; }

        public ObservationInstanceReader Reader { get; }

        public EntryScript Script { get; }

        public ScriptedReaders Readers { get; }

        public int Polls => Volatile.Read(ref _polls);

        private int Published => Volatile.Read(ref _published);

        private static DateTimeOffset RedisTime => DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(1);

        public Task StartAsync() => Readers.PollNowAsync(Instance, CancellationToken.None).GuardedAsync("the reader to start");

        public Task PollAsync() => Readers.PollNowAsync(Instance, CancellationToken.None).GuardedAsync("a poll");

        public Task PollsAsync(int count) =>
            Spin.UntilAsync(() => Published >= 1 + count, because: "the handover's polls to have run");

        public StreamId AddDrainedFramesAndTheOpen()
        {
            var first = Data(FirstSession, 2);
            var last = Data(FirstSession, 3);
            var open = Open(SecondSession, FirstSession, 3);
            Script.Add(first, last, open);
            return open.Id;
        }

        public ObservationHandover Handover(StreamId open)
        {
            var resolver = Substitute.For<IObservationOptInResolver>();
            resolver.ResolveConsumerAsync(Instance, Arg.Any<CancellationToken>()).Returns(_ =>
                new ValueTask<ObservationConsumerTarget?>(
                    new ObservationConsumerTarget(new WorkloadInstanceRef(Instance, WorkloadId), Plugin, 0, Consumer)));
            return new ObservationHandover(
                SecondSession,
                new ObservationConsumerTarget(new WorkloadInstanceRef(Instance, WorkloadId), Plugin, 0, Consumer),
                resolver,
                null,
                Gate,
                LocalSessions,
                Readers,
                new ObservationOpenSignal(
                    Task.FromResult<ObservationOpen?>(new ObservationOpen(open, PriorClosed: true)),
                    new TaskCompletionSource().Task,
                    new TaskCompletionSource().Task),
                Time.GetTimestamp(),
                Budget,
                _options,
                Time,
                _metrics,
                NullLogger.Instance);
        }

        public ObservationCursor Cursor()
        {
            var last = Script.Last;
            return new ObservationCursor(last?.Session ?? FirstSession, 1, new StreamId(10, 0), last?.Id ?? new StreamId(10, 0),
                last?.Q ?? 1, last?.Q ?? 1, DateTimeOffset.UnixEpoch, false, null, null, string.Empty, string.Empty, null,
                string.Empty, 262144, LocalOpt, 0);
        }

        public async ValueTask DisposeAsync()
        {
            Consumer.Release();
            await Reader.DisposeAsync();
        }

        private ObservationStreamEntry Data(Guid session, long q) =>
            new(new StreamId(++_next, 0), ObservationEntryKind.Data, session, q, "vendor.frame", $"msg-{_next}", 1,
                ObservationDrop.None, "{}", null);

        private ObservationStreamEntry Open(Guid session, Guid prior, long priorLastQ) =>
            new(new StreamId(++_next, 0), ObservationEntryKind.Open, session, 0, string.Empty, string.Empty, 1,
                ObservationDrop.None, null, new ObservationMarker(prior, priorLastQ, true, LocalOpt, 0));

        private static HashEntry[] CheckpointEntries() =>
        [
            new("s", FirstSession.ToString("N")),
            new("resumeId", new StreamId(10, 0).ToString()),
            new("q", 1L),
            new("complete", "1"),
            new("bytes", CheckpointText.Length),
            new("at", 1),
            new("json", CheckpointText),
        ];

        private static IConnectionMultiplexer Multiplexer()
        {
            var database = Substitute.For<IDatabase>();
            database.HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(call =>
                Task.FromResult((string)call.Arg<RedisKey>()! == (string)ObservationKeys.Checkpoint(Instance)!
                    ? CheckpointEntries()
                    : []));
            var batch = Substitute.For<IBatch>();
            batch.HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(Task.FromResult(Array.Empty<HashEntry>()));
            batch.ExecuteAsync("TIME", Arg.Any<object[]>()).Returns(_ => Task.FromResult(RedisResult.Create(
                [RedisResult.Create(1_000L, ResultType.Integer), RedisResult.Create(0L, ResultType.Integer)])));
            database.CreateBatch(Arg.Any<object?>()).Returns(batch);
            var multiplexer = Substitute.For<IConnectionMultiplexer>();
            multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
            return multiplexer;
        }

        public sealed class ScriptedReaders(Rig rig) : IObservationReaders
        {
            private readonly SemaphoreSlim _polling = new(1, 1);
            private int _failing;

            public void FailPoll(int number) => Volatile.Write(ref _failing, number);

            public ObservationInstanceReader? Find(Guid instanceId) => rig.Reader;

            public Task RefreshNowAsync(CancellationToken ct) => Task.CompletedTask;

            public async Task<bool> PollNowAsync(Guid instanceId, CancellationToken ct)
            {
                var number = Interlocked.Increment(ref rig._polls);
                if (number == Volatile.Read(ref _failing)) return false;
                await _polling.WaitAsync(ct);
                try
                {
                    var request = await rig.Reader.PrepareAsync(rig.Cursor(), RedisTime, 1, 100, ct);
                    IReadOnlyList<ObservationStreamEntry> entries = request.SkipRead
                        ? []
                        : [.. rig.Script.After(request.After).Take(100)];
                    await rig.Reader.ApplyReadAsync(entries, 100, ct);
                    Interlocked.Increment(ref rig._published);
                    return true;
                }
                finally
                {
                    _polling.Release();
                }
            }
        }
    }

    private sealed class EntryScript
    {
        private readonly List<ObservationStreamEntry> _entries = [];

        public ObservationStreamEntry? Last => _entries.Count == 0 ? null : _entries[^1];

        public void Add(params ObservationStreamEntry[] entries) => _entries.AddRange(entries);

        public IEnumerable<ObservationStreamEntry> After(StreamId id) => _entries.Where(entry => entry.Id > id);
    }

    private sealed class HeldConsumer : IAdapterObservationConsumer
    {
        private readonly Channel<long> _started = Channel.CreateUnbounded<long>();
        private readonly Channel<long> _ended = Channel.CreateUnbounded<long>();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private (long Q, Exception? Failure)? _hold;

        public IReadOnlySet<string> ObservedDataKinds => new HashSet<string> { "vendor.frame" };

        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.None;

        public void Hold(long q, bool fail) =>
            _hold = (q, fail ? new InvalidOperationException("The plugin cannot apply this frame.") : null);

        public void Hold(long q, Exception failure) => _hold = (q, failure);

        public void Release() => _release.TrySetResult();

        public Task StartedAsync(long q) => Read(_started, q, "the plugin to start applying a frame");

        public Task EndedAsync(long q) => Read(_ended, q, "the plugin to end a frame");

        private static async Task Read(Channel<long> channel, long q, string waitedFor)
        {
            while (await channel.Reader.ReadAsync().AsTask().GuardedAsync(waitedFor) != q)
            {
            }
        }

        public async ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
        {
            try
            {
                _started.Writer.TryWrite(observation.Sequence);
                if (_hold is { } hold && hold.Q == observation.Sequence)
                {
                    await _release.Task.WaitAsync(ct);
                    if (hold.Failure is not null) throw hold.Failure;
                }
            }
            finally
            {
                _ended.Writer.TryWrite(observation.Sequence);
            }
        }

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) => ValueTask.CompletedTask;
    }
}
