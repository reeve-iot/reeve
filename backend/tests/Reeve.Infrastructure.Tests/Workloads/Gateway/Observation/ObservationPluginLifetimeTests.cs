using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationPluginLifetimeTests
{
    private const string WorkloadId = "wl-1";
    private static readonly Guid Observed = Guid.NewGuid();

    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly Guid _instanceId = Guid.NewGuid();

    public enum HowItEnds { Stop, Replacement }

    [Theory]
    [InlineData(HowItEnds.Stop)]
    [InlineData(HowItEnds.Replacement)]
    public async Task A_live_session_does_not_keep_the_plugin_the_host_let_go_and_serves_the_one_that_follows(HowItEnds way)
    {
        var factory = new ObservingFactory();
        var (host, rig) = Started(factory);
        await using var session = await rig.CreateSessionAsync(_sessionId);
        await session.CheckpointNowAsync(CancellationToken.None);
        factory.Asked(0).Should().Be(1, "the session asks the plugin it was built for");
        var first = factory.WeakCreated(0);

        if (way == HowItEnds.Stop) host.Stop(); else host.Replace();

        CollectedWhileAlive(first, session).Should().BeTrue("a session keeps an identity, and the host's own reference went with the stop");
        await session.CheckpointNowAsync(CancellationToken.None);
        factory.Asked(0).Should().Be(1, "nothing is asked of a plugin that is no longer running");
        var askedBefore = factory.Asked(1);
        if (way == HowItEnds.Stop) host.Replace();

        await session.CheckpointNowAsync(CancellationToken.None);

        factory.Asked(1).Should().Be(askedBefore + 1, "the session follows the instance id to the plugin that runs now");
        GC.KeepAlive(host);
    }

    [Fact]
    public async Task A_session_that_followed_a_replacement_does_not_keep_the_load_it_followed_to_once_that_is_stopped()
    {
        var factory = new ObservingFactory();
        var (host, rig) = Started(factory);
        await using var session = await rig.CreateSessionAsync(_sessionId);
        await session.CheckpointNowAsync(CancellationToken.None);
        host.Replace();
        await session.CheckpointNowAsync(CancellationToken.None);
        factory.Asked(1).Should().Be(1, "the session followed the instance to the load that runs now");
        var second = factory.WeakCreated(1);

        host.Stop();

        CollectedWhileAlive(second, session).Should().BeTrue("the load a session rebound to is held by the host alone");
        GC.KeepAlive(host);
    }

    [Fact]
    public async Task A_session_over_a_plugin_that_only_publishes_checkpoints_does_not_keep_it_once_stopped()
    {
        var factory = new ObservingFactory(checkpointsOnly: true);
        var (host, rig) = Started(factory);
        await using var session = await rig.CreateSessionAsync(_sessionId);
        await session.CheckpointNowAsync(CancellationToken.None);
        var created = factory.WeakCreated(0);

        host.Stop();

        CollectedWhileAlive(created, session).Should().BeTrue("a plugin that consumes nothing is not held by the session either");
        GC.KeepAlive(host);
    }

    [Fact]
    public async Task A_checkpointer_whose_plugin_is_reloaded_while_it_waits_for_the_gate_asks_neither_load()
    {
        var older = new ObservingPlugin(new Counters(), 0);
        var newer = new ObservingPlugin(new Counters(), 1);
        var resolver = Substitute.For<IObservationOptInResolver>();
        resolver.ResolveCheckpointsAsync(Observed, Arg.Any<CancellationToken>()).Returns(
            new ValueTask<ObservationCheckpointTarget?>(Target(older, 1)),
            new ValueTask<ObservationCheckpointTarget?>(Target(newer, 2)));
        var rig = new Rig(Guid.NewGuid(), null, resolver);
        using var checkpointer = rig.Checkpointer(_sessionId, Target(older, 1));

        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        older.Counters.Asked.Should().Be(0);
        newer.Counters.Asked.Should().Be(0, "a load the checkpointer was not holding when it took the gate is not asked mid-attempt");
    }

    [Fact]
    public async Task A_checkpoint_the_plugin_fails_to_create_because_its_pool_has_no_host_is_logged_at_Warning()
    {
        var logger = new RecordingLogger<ObservationCheckpointer>();

        await CheckpointFailingWithAsync(new PoolFailures().PoolNotRunning("pool"), logger);

        logger.Entries.Should().ContainSingle(e => e.Message.Contains("creating an observation checkpoint"))
            .Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task A_checkpoint_the_plugin_fails_to_create_for_any_other_reason_is_logged_at_Error()
    {
        var logger = new RecordingLogger<ObservationCheckpointer>();

        await CheckpointFailingWithAsync(new InvalidOperationException("the plugin cannot snapshot"), logger);

        logger.Entries.Should().ContainSingle(e => e.Message.Contains("creating an observation checkpoint"))
            .Which.Level.Should().Be(LogLevel.Error);
    }

    private async Task CheckpointFailingWithAsync(Exception failure, ILogger<ObservationCheckpointer> logger)
    {
        var target = new ObservationCheckpointTarget(new WorkloadInstanceRef(Observed, WorkloadId), Guid.Empty, 1,
            new FailingCheckpointPlugin(failure));
        var resolver = Substitute.For<IObservationOptInResolver>();
        resolver.ResolveCheckpointsAsync(Observed, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ObservationCheckpointTarget?>(target));
        var rig = new Rig(Guid.NewGuid(), null, resolver);
        using var checkpointer = rig.Checkpointer(_sessionId, target, logger);

        await checkpointer.CheckpointNowAsync(CancellationToken.None);
    }

    private static ObservationCheckpointTarget Target(ObservingPlugin plugin, long incarnation) =>
        new(new WorkloadInstanceRef(Observed, WorkloadId), Guid.Empty, incarnation, plugin);

    private (RunningPlugin Host, Rig Rig) Started(ObservingFactory factory)
    {
        var host = new RunningPlugin(factory);
        host.Replace();
        return (host, new Rig(_instanceId, host, null));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Alive(WeakReference target) => target.IsAlive;

    private static bool CollectedWhileAlive(WeakReference target, IObservationSession session)
    {
        for (var attempt = 0; attempt < 20 && Alive(target); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        GC.KeepAlive(session);
        return !Alive(target);
    }

    private sealed class RunningPlugin(ObservingFactory factory) : IPluginDataFrameRouter
    {
        private PluginIncarnation? _current;
        private long _number;

        public void Stop() => _current = null;

        public void Replace() => _current = new PluginIncarnation(factory.Create(), ++_number);

        public PluginIncarnation? ResolvePluginIncarnation(Guid pluginInstanceId) => _current;

        public IAdapterObservationConsumer? ResolveObservationConsumer(Guid pluginInstanceId) =>
            _current?.Plugin as IAdapterObservationConsumer;

        public bool IsInstanceLoaded(Guid pluginInstanceId) => _current is not null;

        public string? GetPluginVersion(Guid pluginInstanceId) => null;

        public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId) => null;

        public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId) => null;
    }

    private class StubPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Counters
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public void Ask() => Interlocked.Increment(ref _asked);
    }

    private sealed class ObservingPlugin(Counters counters, int load) : StubPlugin, IAdapterObservationConsumer,
        IAdapterObservationCheckpointSource
    {
        public Counters Counters => counters;

        public int Load => load;

        public IReadOnlySet<string> ObservedDataKinds { get; } = new HashSet<string> { "reading" };

        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.None;

        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct)
        {
            counters.Ask();
            return ValueTask.FromResult<AdapterObservationCheckpoint?>(new AdapterObservationCheckpoint("{}", true));
        }

        public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct) =>
            ValueTask.CompletedTask;
    }

    private sealed class FailingCheckpointPlugin(Exception failure) : StubPlugin, IAdapterObservationCheckpointSource
    {
        public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
            throw failure;

        public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct) =>
            ValueTask.CompletedTask;
    }

    private sealed class CheckpointsOnlyPlugin(Counters counters) : StubPlugin, IAdapterObservationCheckpointSource
    {
        public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct)
        {
            counters.Ask();
            return ValueTask.FromResult<AdapterObservationCheckpoint?>(new AdapterObservationCheckpoint("{}", true));
        }

        public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct) =>
            ValueTask.CompletedTask;
    }

    private sealed class ObservingFactory(bool checkpointsOnly = false)
    {
        private readonly List<WeakReference> _created = [];
        private readonly List<Counters> _counters = [];

        public int Asked(int load) => load < _counters.Count ? _counters[load].Asked : 0;

        public WeakReference WeakCreated(int load) => _created[load];

        public IReevePlugin Create()
        {
            var counters = new Counters();
            IReevePlugin plugin = checkpointsOnly ? new CheckpointsOnlyPlugin(counters) : new ObservingPlugin(counters, _counters.Count);
            _counters.Add(counters);
            _created.Add(new WeakReference(plugin));
            return plugin;
        }
    }

    private sealed class Rig
    {
        private readonly IObservationOptInResolver _resolver;
        private readonly RedisObservationStore _store;
        private readonly ObservationShareProvider _shares;
        private readonly ObservationDispatchGate _gate;
        private readonly WorkloadObservationReplicationOptions _options = new();
        private readonly ObservationMetrics _metrics = ObservationTestTelemetry.Metrics();

        public Rig(Guid pluginInstanceId, IPluginDataFrameRouter? host, IObservationOptInResolver? resolver)
        {
            _resolver = resolver ?? ResolverOver(pluginInstanceId, host!);
            _store = new RedisObservationStore(Multiplexer(), _metrics, NullLogger<RedisObservationStore>.Instance);
            _shares = new ObservationShareProvider(_ => Task.FromResult(1L),
                Microsoft.Extensions.Options.Options.Create(_options), TimeProvider.System, _metrics,
                NullLogger<ObservationShareProvider>.Instance);
            _gate = new ObservationDispatchGate(Microsoft.Extensions.Options.Options.Create(_options), TimeProvider.System,
                _metrics, NullLogger<ObservationDispatchGate>.Instance);
            SessionId = Guid.Empty;
        }

        private Guid SessionId { get; set; }

        public async Task<IObservationSession> CreateSessionAsync(Guid sessionId)
        {
            SessionId = sessionId;
            var mode = ObservationReplicationTestMode.Create(true);
            var factory = new ObservationSessionFactory(mode, Microsoft.Extensions.Options.Options.Create(_options),
                new ObservationLocalSessions(TimeProvider.System), TimeProvider.System, NullLoggerFactory.Instance,
                () => new ObservationReplicationServices(_store, _shares, _gate, _resolver, Substitute.For<IObservationReaders>(),
                    _metrics, NoObservationAppendHints.Instance));
            return await factory.CreateAsync(
                new ObservationRegistration(Observed, sessionId, TimeProvider.System.GetTimestamp(), null),
                _ => Task.FromResult(true), _ => Task.CompletedTask, CancellationToken.None);
        }

        public ObservationCheckpointer Checkpointer(Guid sessionId, ObservationCheckpointTarget target,
            ILogger<ObservationCheckpointer>? logger = null)
        {
            SessionId = sessionId;
            return new ObservationCheckpointer(target.Instance, sessionId, target, _resolver, () => (1, null), _store, _shares,
                _gate, _options, TimeProvider.System, _metrics, logger ?? NullLogger<ObservationCheckpointer>.Instance);
        }

        private static IObservationOptInResolver ResolverOver(Guid pluginInstanceId, IPluginDataFrameRouter host)
        {
            var targets = Substitute.For<IWorkloadDeviceIngestionResolver>();
            targets.ResolveTargetAsync(Observed, Arg.Any<CancellationToken>()).Returns(new ValueTask<WorkloadIngestionTarget?>(
                new WorkloadIngestionTarget(Substitute.For<IDeviceEventSink>(), pluginInstanceId, "acme/adapter", WorkloadId)));
            return new ObservationOptInResolver(ObservationReplicationTestMode.Create(true), targets,
                host, NullLogger<ObservationOptInResolver>.Instance);
        }

        private IConnectionMultiplexer Multiplexer()
        {
            var database = Substitute.For<IDatabase>();
            database.HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(call =>
            {
                if ((string)call.Arg<RedisKey>()! != (string)ObservationKeys.Cur(Observed)!) return Task.FromResult(Array.Empty<HashEntry>());
                return Task.FromResult<HashEntry[]>(
                [
                    new("s", SessionId.ToString("N")), new("gen", 1), new("openId", "1-0"), new("lastId", "1-0"),
                ]);
            });
            var multiplexer = Substitute.For<IConnectionMultiplexer>();
            multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
            return multiplexer;
        }
    }
}
