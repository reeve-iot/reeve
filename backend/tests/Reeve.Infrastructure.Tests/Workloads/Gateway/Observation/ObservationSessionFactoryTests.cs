using System.Text.Json;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationSessionFactoryTests
{
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly WorkloadObservationReplicationOptions Options = new();
    private static readonly ObservationOptIn Replicating =
        ObservationOptIn.From(new HashSet<string> { "vendor" }, ObservedTelemetry.State, "acme/adapter", "1.0.0");

    private readonly IObservationOptInResolver _resolver = Substitute.For<IObservationOptInResolver>();
    private readonly IObservationReaders _readers = Substitute.For<IObservationReaders>();
    private readonly ObservationDispatchGate _gate = new(Microsoft.Extensions.Options.Options.Create(Options), TimeProvider.System,
        ObservationTestTelemetry.Metrics(), NullLogger<ObservationDispatchGate>.Instance);
    private readonly RecordingLoggerFactory _loggers = new();
    private readonly ObservationLocalSessions _localSessions = new(TimeProvider.System);
    private int _replicationResolved;
    private int _replicationFailures;
    private ManualResetEventSlim? _replicationBlocked;

    private ObservationSessionFactory Build(bool multiReplica = true, TimeProvider? time = null,
        IObservationOptInResolver? resolver = null)
    {
        var mode = Substitute.For<IObservationReplicationMode>();
        mode.Enabled.Returns(multiReplica);
        mode.AnnouncesSessions.Returns(multiReplica);
        var store = new RedisObservationStore(Substitute.For<IConnectionMultiplexer>(), ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance);
        var shares = new ObservationShareProvider(_ => Task.FromResult(1L), Microsoft.Extensions.Options.Options.Create(Options),
            TimeProvider.System,
            ObservationTestTelemetry.Metrics(), NullLogger<ObservationShareProvider>.Instance);
        return new ObservationSessionFactory(mode, Microsoft.Extensions.Options.Options.Create(Options), _localSessions,
            time ?? TimeProvider.System, _loggers, () =>
            {
                Interlocked.Increment(ref _replicationResolved);
                _replicationBlocked?.Wait();
                if (_replicationFailures > 0 && Interlocked.Decrement(ref _replicationFailures) >= 0)
                    throw new InvalidOperationException("Redis is not configured yet.");
                return new ObservationReplicationServices(store, shares, _gate, resolver ?? _resolver, _readers, ObservationTestTelemetry.Metrics(),
                    NoObservationAppendHints.Instance);
            });
    }

    private static ObservationSessionWriter Writer(ObservationWriteQueue queue)
    {
        var store = new RedisObservationStore(Substitute.For<IConnectionMultiplexer>(), ObservationTestTelemetry.Metrics(),
            NullLogger<RedisObservationStore>.Instance);
        var shares = new ObservationShareProvider(_ => Task.FromResult(1L), Microsoft.Extensions.Options.Options.Create(Options),
            TimeProvider.System,
            ObservationTestTelemetry.Metrics(), NullLogger<ObservationShareProvider>.Instance);
        return new ObservationSessionWriter(Instance, "wl-1", Guid.NewGuid(), Replicating, store, shares, queue, Options,
            _ => Task.FromResult(true), _ => Task.CompletedTask, TimeProvider.System, TimeProvider.System.GetTimestamp(), null,
            NoObservationAppendHints.Instance, ObservationTestTelemetry.Metrics(), NullLogger<ObservationSessionWriter>.Instance);
    }

    private void ConsumedBy(IAdapterObservationConsumer? consumer) =>
        _resolver.ResolveConsumerAsync(Instance, Arg.Any<CancellationToken>()).Returns(
            new ValueTask<ObservationConsumerTarget?>(consumer is null
                ? null
                : new ObservationConsumerTarget(new WorkloadInstanceRef(Instance, "wl-1"), Instance, 0, consumer)));

    private void Resolves(ObservationOptIn optIn) =>
        _resolver.ResolveAsync(Instance, Arg.Any<CancellationToken>()).Returns(new ValueTask<ObservationOptIn>(optIn));

    private static Task<IObservationSession> CreateAsync(ObservationSessionFactory factory, Guid? session = null) =>
        factory.CreateAsync(new ObservationRegistration(Instance, session ?? Guid.NewGuid(), TimeProvider.System.GetTimestamp(), null),
            _ => Task.FromResult(true), _ => Task.CompletedTask, CancellationToken.None);

    private static SessionEnvelope State() =>
        SessionProtocol.CreateData(new DeviceStateMessage("dev", new Dictionary<string, object> { ["on"] = true }));

    private static SessionEnvelope Vendor(string kind = "vendor") =>
        new(Guid.NewGuid().ToString(), SessionFrameType.Data, JsonDocument.Parse("""{"x":1}""").RootElement, kind);

    private static SessionEnvelope Health() =>
        SessionProtocol.CreateData(new AdapterHealthMessage("acme", "a-1", AdapterStatus.Online, "1", ["acme"]));

    private static SessionEnvelope Snapshot() =>
        SessionProtocol.CreateSnapshot(new SnapshotPayload([], []));

    private static SessionEnvelope CommandResponse() =>
        new(Guid.NewGuid().ToString(), SessionFrameType.CommandResponse, JsonDocument.Parse("{}").RootElement);

    [Fact]
    public async Task A_single_replica_host_gets_the_no_op_session_without_resolving_anything_replication_needs()
    {
        Resolves(Replicating);

        var session = await CreateAsync(Build(multiReplica: false));

        session.Should().BeSameAs(NoObservationSession.Instance);
        _replicationResolved.Should().Be(0, "a single-replica host may run without Redis");
        await _resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default, default);
    }

    [Fact]
    public async Task A_single_replica_session_never_holds_a_frame_back()
    {
        Resolves(Replicating);
        ConsumedBy(new FakeConsumer());

        var session = await CreateAsync(Build(multiReplica: false));

        (await session.TryBufferAsync(State(), 1, () => Task.CompletedTask)).Should().BeFalse();
    }

    [Fact]
    public async Task A_session_that_replicates_nothing_never_holds_a_frame_back()
    {
        Resolves(ObservationOptIn.Off);
        ConsumedBy(new FakeConsumer());

        await using var session = await CreateAsync(Build());

        (await session.TryBufferAsync(State(), 1, () => Task.CompletedTask)).Should().BeFalse();
    }

    [Fact]
    public async Task A_plugin_that_consumes_no_observations_never_holds_a_frame_back()
    {
        Resolves(Replicating);
        ConsumedBy(null);

        await using var session = await CreateAsync(Build());

        (await session.TryBufferAsync(State(), 1, () => Task.CompletedTask)).Should().BeFalse();
    }

    [Fact]
    public async Task A_replicating_session_holds_plugin_bound_frames_back_and_lets_the_rest_through()
    {
        Resolves(Replicating);
        ConsumedBy(new FakeConsumer());

        await using var session = await CreateAsync(Build());

        (await session.TryBufferAsync(State(), 1, () => Task.CompletedTask)).Should().BeTrue();
        (await session.TryBufferAsync(Snapshot(), 1, () => Task.CompletedTask)).Should().BeTrue();
        (await session.TryBufferAsync(CommandResponse(), 1, () => Task.CompletedTask)).Should().BeFalse();
    }

    [Fact]
    public async Task A_single_replica_host_reserves_no_generation_and_resolves_nothing_replication_needs()
    {
        var session = Guid.NewGuid();

        var registration = await Build(multiReplica: false).ReserveAsync(Instance, session, 77, CancellationToken.None);

        registration.Should().Be(new ObservationRegistration(Instance, session, 77, null));
        _replicationResolved.Should().Be(0);
    }

    [Fact]
    public async Task A_replication_graph_that_fails_to_build_fails_the_session_and_is_built_again_for_the_next()
    {
        Resolves(Replicating);
        _replicationFailures = 1;
        var factory = Build();

        var first = async () => await CreateAsync(factory);
        await first.Should().ThrowAsync<InvalidOperationException>();
        await using var second = await CreateAsync(factory);

        second.Should().NotBeSameAs(NoObservationSession.Instance);
        second.Assign(State(), DateTimeOffset.UtcNow).Should().Be(1);
        _replicationResolved.Should().Be(2);
    }

    [Fact]
    public async Task A_reservation_that_fails_is_left_to_the_first_open_with_a_warning()
    {
        var session = Guid.NewGuid();

        var registration = await Build().ReserveAsync(Instance, session, 77, CancellationToken.None);

        registration.Should().Be(new ObservationRegistration(Instance, session, 77, null));
        _loggers.Levels.Should().Contain(LogLevel.Warning);
    }

    [Fact]
    public async Task A_reservation_whose_first_use_blocks_while_connecting_still_gives_up_at_its_timeout()
    {
        var connecting = new ManualResetEventSlim();
        _replicationBlocked = connecting;
        using var hangGuard = new Timer(_ => connecting.Set(), null, TimeSpan.FromSeconds(20), Timeout.InfiniteTimeSpan);
        var session = Guid.NewGuid();

        var registration = await Build(time: new ImmediateTimers()).ReserveAsync(Instance, session, 77, CancellationToken.None);

        connecting.IsSet.Should().BeFalse("the reservation returned while the connect was still blocked");
        registration.Should().Be(new ObservationRegistration(Instance, session, 77, null));
        _loggers.Levels.Should().Contain(LogLevel.Warning);
        connecting.Set();
    }

    [Fact]
    public async Task Sessions_report_their_checkpoint_position_and_the_no_op_session_reports_none()
    {
        Resolves(Replicating);
        await using var session = await CreateAsync(Build());

        session.Assign(State(), DateTimeOffset.UtcNow);
        session.Assign(State(), DateTimeOffset.UtcNow);
        session.Completed(1);

        session.CheckpointPosition().Should().Be((1L, (StreamId?)null), "nothing was appended, so the open id is the resume point");
        NoObservationSession.Instance.CheckpointPosition().Should().Be((0L, (StreamId?)null));
    }

    [Fact]
    public async Task The_no_op_session_assigns_nothing_never_waits_to_dispatch_and_completes_at_once()
    {
        var session = NoObservationSession.Instance;

        session.Assign(State(), DateTimeOffset.UtcNow).Should().Be(0);
        var first = session.EnterDispatchAsync(CancellationToken.None);
        var second = session.EnterDispatchAsync(CancellationToken.None);

        first.IsCompleted.Should().BeTrue();
        second.IsCompleted.Should().BeTrue();
        (await first).Dispose();
        (await second).Dispose();
        session.Completed(1);
        session.RunAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        session.CloseAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        await session.DisposeAsync();
    }

    [Fact]
    public async Task A_multi_replica_session_whose_opt_in_is_off_assigns_nothing_and_does_not_gate_dispatch()
    {
        Resolves(ObservationOptIn.Off);
        var factory = Build();
        await using var a = await CreateAsync(factory);
        await using var b = await CreateAsync(factory);

        a.Should().NotBeSameAs(NoObservationSession.Instance, "the session still takes part in the chain");
        a.Assign(State(), DateTimeOffset.UtcNow).Should().Be(0);
        a.Assign(Vendor(), DateTimeOffset.UtcNow).Should().Be(0);
        a.Assign(Snapshot(), DateTimeOffset.UtcNow).Should().Be(0);

        using var held = await a.EnterDispatchAsync(CancellationToken.None);
        var other = b.EnterDispatchAsync(CancellationToken.None);
        other.IsCompleted.Should().BeTrue("an inactive gate never serialises");
        (await other).Dispose();
        _gate.TrackedInstances.Should().Be(0);
    }

    [Fact]
    public async Task A_replicating_session_assigns_contiguous_sequence_numbers_to_observed_frames_only()
    {
        Resolves(Replicating);
        await using var session = await CreateAsync(Build());
        var now = DateTimeOffset.UtcNow;

        var assigned = new[]
        {
            session.Assign(State(), now),
            session.Assign(Health(), now),
            session.Assign(Vendor(), now),
            session.Assign(CommandResponse(), now),
            session.Assign(Snapshot(), now),
            session.Assign(Vendor("not-listed"), now),
            session.Assign(State(), now),
        };

        assigned.Should().Equal(1, 0, 2, 0, 0, 0, 3);
    }

    [Fact]
    public async Task The_gate_serialises_dispatch_of_two_replicating_sessions_of_one_instance()
    {
        Resolves(Replicating);
        var factory = Build();
        await using var a = await CreateAsync(factory);
        await using var b = await CreateAsync(factory);

        var first = await a.EnterDispatchAsync(CancellationToken.None);
        var second = b.EnterDispatchAsync(CancellationToken.None).AsTask();
        second.IsCompleted.Should().BeFalse("another session of the instance is inside a plugin call");

        first.Dispose();
        (await second).Dispose();
        _gate.TrackedInstances.Should().Be(0);
    }

    [Fact]
    public async Task An_opt_in_that_does_not_resolve_in_time_leaves_the_session_off_and_cancels_the_resolution()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _resolver.ResolveAsync(Instance, Arg.Any<CancellationToken>()).Returns(call =>
        {
            var ct = call.Arg<CancellationToken>();
            ct.Register(() => cancelled.TrySetResult());
            return new ValueTask<ObservationOptIn>(new TaskCompletionSource<ObservationOptIn>().Task);
        });

        await using var session = await CreateAsync(Build(time: new ImmediateTimers()));

        session.Assign(State(), DateTimeOffset.UtcNow).Should().Be(0);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(20));
        _loggers.Levels.Should().Contain(LogLevel.Warning);
    }

    [Fact]
    public async Task An_opt_in_resolution_that_throws_leaves_the_session_off_with_a_warning()
    {
        _resolver.ResolveAsync(Instance, Arg.Any<CancellationToken>())
            .Returns<ValueTask<ObservationOptIn>>(_ => throw new InvalidOperationException("boom"));

        await using var session = await CreateAsync(Build());

        session.Should().NotBeSameAs(NoObservationSession.Instance);
        session.Assign(State(), DateTimeOffset.UtcNow).Should().Be(0);
        _loggers.Levels.Should().Contain(LogLevel.Warning);
    }

    [Fact]
    public async Task A_consumer_that_cannot_be_resolved_still_leaves_the_session_its_workload_id()
    {
        Resolves(Replicating);
        _resolver.ResolveConsumerAsync(Instance, Arg.Any<CancellationToken>())
            .Returns<ValueTask<ObservationConsumerTarget?>>(_ => throw new InvalidOperationException("boom"));
        _resolver.ResolveWorkloadIdAsync(Instance, Arg.Any<CancellationToken>()).Returns(new ValueTask<string?>("wl-1"));

        await using var session = await CreateAsync(Build());

        var replicating = session.Should().BeOfType<ReplicatingObservationSession>().Subject;
        replicating.Report.WorkloadId.Should().Be("wl-1", "every instrument of a replicating writer is labelled by it");
    }

    [Fact]
    public async Task A_frame_abandoned_by_a_session_without_a_handover_is_a_hole_the_local_reader_hands_back()
    {
        Resolves(Replicating);
        _resolver.ResolveConsumerAsync(Instance, Arg.Any<CancellationToken>())
            .Returns<ValueTask<ObservationConsumerTarget?>>(_ => throw new InvalidOperationException("boom"));
        var sessionId = Guid.NewGuid();
        await using var session = await CreateAsync(Build(), sessionId);
        var applied = session.Assign(State(), DateTimeOffset.UtcNow);
        session.Completed(applied);
        var abandoned = session.Assign(State(), DateTimeOffset.UtcNow);
        _readers.ClearReceivedCalls();

        session.Abandoned(abandoned);

        _localSessions.Produced(Instance, sessionId, applied).Should().BeTrue("the plugin has what the sink ran for");
        _localSessions.Produced(Instance, sessionId, abandoned).Should()
            .BeFalse("the plugin never saw it, so the reader must hand it back rather than skip it as this process's own");
        _readers.Received(1).Find(Instance);
    }

    [Fact]
    public void Abandoning_a_frame_reports_its_hole_before_the_frame_can_be_read()
    {
        var queue = new ObservationWriteQueue(WorkloadObservationReplicationOptions.MiB,
            new ObservationProcessBudget(WorkloadObservationReplicationOptions.MiB));
        int? publishableWhenReported = null;
        var session = new ReplicatingObservationSession(Instance, "wl-1", Replicating, Writer(queue), null,
            NoObservationSession.NoLease, null, null, _ => publishableWhenReported = queue.Count);

        session.Abandoned(session.Assign(Vendor(), DateTimeOffset.UtcNow));

        publishableWhenReported.Should().Be(0,
            "a replica must not be able to read the frame before its owner has recorded that it lacks it");
        queue.Count.Should().Be(1, "and it is published after that, so a recovery may still deliver it");
    }

    [Fact]
    public void An_abandoned_frame_never_becomes_the_resume_id_of_the_checkpoint_it_caps()
    {
        var queue = new ObservationWriteQueue(WorkloadObservationReplicationOptions.MiB,
            new ObservationProcessBudget(WorkloadObservationReplicationOptions.MiB));
        var session = new ReplicatingObservationSession(Instance, "wl-1", Replicating, Writer(queue), null,
            NoObservationSession.NoLease, null, null, _ => { });

        session.Completed(session.Assign(Vendor(), DateTimeOffset.UtcNow));
        Append(queue, new StreamId(101, 0));
        session.Abandoned(session.Assign(Vendor(), DateTimeOffset.UtcNow));
        Append(queue, new StreamId(102, 0));

        queue.CheckpointPosition().Should().Be((1L, (StreamId?)new StreamId(101, 0)));
    }

    private static void Append(ObservationWriteQueue queue, StreamId id)
    {
        var taken = queue.Peek(int.MaxValue, WorkloadObservationReplicationOptions.MiB);
        queue.Acknowledge(taken, taken.Select(entry => (entry.Q, id)).ToList());
    }

    [Fact]
    public async Task A_replicating_session_is_live_locally_until_its_close_returns()
    {
        Resolves(Replicating);
        var session = Guid.NewGuid();
        await using var replicating = await CreateAsync(Build(), session);

        _localSessions.IsLive(Instance).Should().BeTrue("the reader delivers nothing while this process observes");
        _localSessions.Produced(Instance, session).Should().BeTrue();

        await replicating.CloseAsync(CancellationToken.None);

        _localSessions.IsLive(Instance).Should().BeFalse();
        _localSessions.Produced(Instance, session).Should().BeTrue("the reader still skips what this process produced");
    }

    [Fact]
    public async Task A_session_whose_handover_has_not_concluded_vouches_for_nothing()
    {
        Resolves(Replicating);
        ConsumedBy(new FakeConsumer());

        await using var replicating = await CreateAsync(Build(), Guid.NewGuid());

        _localSessions.OwnerComplete(Instance).Should()
            .BeFalse("its drain has not yet handed the plugin what the owner before it left");
    }

    [Fact]
    public async Task A_session_with_no_handover_to_wait_for_vouches_from_the_start()
    {
        Resolves(Replicating);
        ConsumedBy(null);

        await using var replicating = await CreateAsync(Build(), Guid.NewGuid());

        _localSessions.OwnerComplete(Instance).Should().BeTrue("there is nothing for this owner to take over");
    }

    [Fact]
    public async Task A_session_whose_opt_in_is_off_produces_nothing_and_never_suppresses_the_reader()
    {
        Resolves(ObservationOptIn.Off);
        var session = Guid.NewGuid();

        await using var off = await CreateAsync(Build(), session);

        _localSessions.IsLive(Instance).Should().BeFalse();
        _localSessions.Produced(Instance, session).Should().BeFalse();
    }

    [Fact]
    public async Task A_single_replica_session_is_never_live_locally()
    {
        Resolves(Replicating);
        var session = Guid.NewGuid();

        await using var none = await CreateAsync(Build(multiReplica: false), session);

        _localSessions.IsLive(Instance).Should().BeFalse();
        _localSessions.Produced(Instance, session).Should().BeFalse();
    }

    [Fact]
    public async Task A_session_disposed_without_a_close_still_releases_the_instance()
    {
        Resolves(Replicating);
        var replicating = await CreateAsync(Build(), Guid.NewGuid());

        await replicating.DisposeAsync();

        _localSessions.IsLive(Instance).Should().BeFalse();
    }

    [Fact]
    public async Task A_same_replica_supersede_keeps_the_instance_live_until_the_older_session_closes()
    {
        Resolves(Replicating);
        var factory = Build();
        var older = await CreateAsync(factory, Guid.NewGuid());
        var newer = Guid.NewGuid();
        await using var fresh = await CreateAsync(factory, newer);

        var waiting = _localSessions.WhenOldLoopsExitedAsync(Instance, newer, CancellationToken.None);

        waiting.IsCompleted.Should().BeFalse("the older loop has not closed yet");
        await older.CloseAsync(CancellationToken.None);
        await waiting.WaitAsync(TimeSpan.FromSeconds(20));
        _localSessions.IsLive(Instance).Should().BeTrue("the superseding session is live");
        await older.DisposeAsync();
    }

    private sealed class ImmediateTimers : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, period);
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory, ILogger
    {
        private readonly List<LogLevel> _levels = [];

        public IReadOnlyList<LogLevel> Levels
        {
            get { lock (_levels) return _levels.ToList(); }
        }

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_levels) _levels.Add(logLevel);
        }
    }
    private sealed class FakeConsumer : IAdapterObservationConsumer
    {
        public IReadOnlySet<string> ObservedDataKinds => new HashSet<string> { "vendor" };
        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.State;

        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) => ValueTask.CompletedTask;
    }


}
