using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.IntegrationTests.Workloads.Observation;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;
using WorkloadInstanceRef = Reeve.PluginAbstractions.WorkloadInstanceRef;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

internal sealed class CrossReplicaObservationHarness(RedisContainerFixture redis)
{
    internal const string ModuleId = "acme.xrep";
    internal const string WorkloadId = "wl-xrep";
    internal const string PluginVersion = "1.0";
    internal const string Kind = "k";

    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);

    internal static readonly DateTimeOffset Now = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);

    private static readonly Guid PluginInstanceId = Guid.NewGuid();
    private static readonly Guid SecondPluginInstanceId = Guid.NewGuid();

    private readonly List<Replica> _replicas = [];
    private IConnectionMultiplexer _probe = null!;

    internal Guid Instance { get; } = Guid.NewGuid();

    internal Guid Second { get; } = Guid.NewGuid();

    internal Adapter Device { get; } = new();

    internal Adapter Spare { get; } = new(101);

    internal Adapter SecondDevice { get; } = new(201);

    internal RedisObservationStore Store { get; private set; } = null!;

    internal IEnumerable<Plugin> AllPlugins() => _replicas.Select(r => r.Plugin);

    internal static string Frame(int n) => $"f{n}";

    internal static IReadOnlyList<string> Frames(int from, int to) => [.. Enumerable.Range(from, to - from + 1).Select(Frame)];

    internal static long BufferCost(int from, int to) =>
        Enumerable.Range(from, to - from + 1)
            .Sum(n => ObservationWriteQueue.DataCost(Kind, Frame(n), Adapter.Payload(n).Length));

    internal async Task InitializeAsync()
    {
        _probe = await redis.ConnectAsync();
        Store = new RedisObservationStore(_probe, ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance);
    }

    internal async Task DisposeAsync()
    {
        foreach (var replica in _replicas) await replica.DisposeAsync();
        var db = _probe.GetDatabase();
        foreach (var instance in new[] { Instance, Second })
        {
            await db.KeyDeleteAsync(ObservationKeys.All(instance));
            await db.SetRemoveAsync(ObservationKeys.Instances, instance.ToString("N"));
        }

        _probe.Dispose();
    }

    internal async Task<IReadOnlyList<string>> ChainAsync(Guid? instance = null)
    {
        var entries = await _probe.GetDatabase().StreamRangeAsync(ObservationKeys.Stream(instance ?? Instance));
        return [.. entries.Select(e => (string?)e["g"] switch
        {
            null => $"data:{e["s"]}:{e["q"]}",
            "open" when !string.IsNullOrEmpty((string?)e["prior"]) => $"open:{e["s"]}:prior={e["prior"]}:clean={e["priorClosed"]}",
            "open" => $"open:{e["s"]}",
            "close" => $"close:{e["s"]}:{e["last"]}",
            var marker => $"{marker}:{e["s"]}:{e["q"]}",
        })];
    }

    internal async Task<IReadOnlyList<string>> OpensAsync() =>
        [.. (await ChainAsync()).Where(e => e.StartsWith("open:", StringComparison.Ordinal))];

    internal async Task<Replica> StartReplicaAsync(string replicaId, int pollMs = 50, bool reading = true,
        TimeSpan? pluginDelay = null, bool enabled = true, long? handoverBufferBytes = null,
        long? handoverProcessBytes = null, bool second = false,
        ObservationReaderMode readerMode = ObservationReaderMode.Polling, int idlePollMs = 5_000)
    {
        var options = new WorkloadObservationReplicationOptions
        {
            HandoverBufferBytes = handoverBufferBytes ?? 16 * WorkloadObservationReplicationOptions.MiB,
            HandoverBufferProcessBytes = handoverProcessBytes ?? 64 * WorkloadObservationReplicationOptions.MiB,
            TotalBudgetBytes = 64 * WorkloadObservationReplicationOptions.MiB,
            PerStreamBudgetBytes = 64 * WorkloadObservationReplicationOptions.MiB,
            BatchIntervalMilliseconds = 5,
            HeartbeatIntervalMilliseconds = 100,
            OpenRetryMilliseconds = 20,
            HandoverGraceMilliseconds = (int)Grace.TotalMilliseconds,
            CloseFlushMilliseconds = 5_000,
            PollIntervalMilliseconds = pollMs,
            InstanceCountCacheSeconds = 3600,
            CheckpointIntervalSeconds = 1,
            ReaderMode = readerMode,
            IdlePollIntervalMilliseconds = idlePollMs,
        };
        List<Unit> units = [new(Instance, PluginInstanceId, Device)];
        if (second) units.Add(new Unit(Second, SecondPluginInstanceId, SecondDevice));
        var replica = new Replica(replicaId, units, options, pluginDelay ?? TimeSpan.Zero, enabled,
            await ConnectNamedAsync(ClientName(replicaId)), await redis.ConnectAsync());
        _replicas.Add(replica);
        await replica.StartAsync(reading);
        return replica;
    }

    internal async Task<int> KillSubscriptionsAsync()
    {
        await using var admin = await AdminAsync();
        var server = admin.GetServer(admin.GetEndPoints()[0]);
        var killed = 0;
        foreach (var client in await SubscribersAsync(server, ClientName(string.Empty)))
            killed += (int)await server.ClientKillAsync(id: client.Id);
        return killed;
    }

    internal async Task<long?> SubscribedChannelsAsync(string replicaId)
    {
        await using var admin = await AdminAsync();
        var mine = await SubscribersAsync(admin.GetServer(admin.GetEndPoints()[0]), ClientName(replicaId));
        return mine.Count == 0 ? null : mine.Sum(client => (long)client.SubscriptionCount);
    }

    private static async Task<IReadOnlyList<ClientInfo>> SubscribersAsync(IServer server, string namePrefix) =>
        [.. (await server.ClientListAsync()).Where(client => client.ClientType == ClientType.PubSub
                                                             && client.Name?.StartsWith(namePrefix, StringComparison.Ordinal) == true)];

    private string ClientName(string replicaId) => $"xrep-{Instance:N}-{replicaId}";

    private async Task<IConnectionMultiplexer> ConnectNamedAsync(string name)
    {
        var config = ConfigurationOptions.Parse(redis.ConnectionString);
        config.AbortOnConnectFail = false;
        config.ClientName = name;
        return await ConnectionMultiplexer.ConnectAsync(config);
    }

    private async Task<IConnectionMultiplexer> AdminAsync()
    {
        var config = ConfigurationOptions.Parse(redis.ConnectionString);
        config.AllowAdmin = true;
        config.AbortOnConnectFail = false;
        return await ConnectionMultiplexer.ConnectAsync(config);
    }

    internal static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!await condition())
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException($"Timed out waiting until {what}.");
            await Task.Delay(20);
        }
    }

    internal static Task EventuallyAsync(Func<bool> condition, string what) =>
        EventuallyAsync(() => Task.FromResult(condition()), what);

    internal sealed record Unit(Guid InstanceId, Guid PluginInstanceId, Adapter Device);

    internal sealed class Replica : IAsyncDisposable
    {
        private readonly IReadOnlyList<Unit> _units;
        private readonly IReadOnlyList<Plugin> _plugins;
        private readonly WorkloadObservationReplicationOptions _options;
        private readonly ObservationMeterProbe _meters = new();
        private readonly IConnectionMultiplexer _app;
        private readonly IConnectionMultiplexer _observation;
        private readonly RedisClusterBus _redisBus;
        private readonly ServiceProvider _rows;
        private readonly WorkloadSessionClusterListener _listener;
        private readonly ObservationSessionFactory _factory;
        private readonly List<LiveSession> _sessions = [];
        private bool _reading;
        private bool _killed;

        public Replica(string replicaId, IReadOnlyList<Unit> units, WorkloadObservationReplicationOptions options,
            TimeSpan pluginDelay, bool enabled, IConnectionMultiplexer app, IConnectionMultiplexer observation)
        {
            _units = units;
            _plugins = [.. units.Select(unit => new Plugin(pluginDelay, unit.Device))];
            _options = options;
            _app = app;
            _observation = observation;

            var identity = Substitute.For<IReplicaIdentity>();
            identity.ReplicaId.Returns(replicaId);
            var mode = ObservationReplicationTestMode.Create(enabled, clustered: true);
            _redisBus = new RedisClusterBus(app, identity, new DomainMetrics(new NoOpMeterFactory()),
                NullLogger<RedisClusterBus>.Instance);
            var bus = new LossyBus(new WorkloadClusterBus(new Lazy<IClusterBus>(() => _redisBus)), Nudges);
            var hintBus = new LossyHintBus(_redisBus, Nudges);
            var notifier = new WorkloadPresenceNotifier(bus, NullLogger<WorkloadPresenceNotifier>.Instance);
            Registry = new RedisWorkloadSessionRegistry(
                new RedisWorkloadPresenceStore(new Lazy<IConnectionMultiplexer>(() => app), NullLogger<RedisWorkloadPresenceStore>.Instance), identity, bus, notifier,
                new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new StubClock(Now),
                new InProcessWorkloadCommandAwaiter(), Options.Create(new WorkloadGatewayOptions()),
                NullLogger<RedisWorkloadSessionRegistry>.Instance);
            _listener = new WorkloadSessionClusterListener(Registry, bus, NullLogger<WorkloadSessionClusterListener>.Instance);

            var proxy = Substitute.For<IConnectionMultiplexer>();
            proxy.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_ =>
                Outage.Cuts() ? throw new InvalidOperationException("cut off from Redis") : observation.GetDatabase());
            var store = new RedisObservationStore(proxy, ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance);

            var wrapped = Options.Create(options);
            var metrics = _meters.Metrics;
            var router = new Router(units.Zip(_plugins).ToDictionary(pair => pair.First.PluginInstanceId, pair => pair.Second));
            var targets = new Targets(units);
            var optIns = new ObservationOptInResolver(mode, targets, router, NullLogger<ObservationOptInResolver>.Instance);
            var gate = new ObservationDispatchGate(wrapped, Time, metrics, NullLogger<ObservationDispatchGate>.Instance);
            var localSessions = new ObservationLocalSessions(Time);
            var services = new ServiceCollection();
            services.AddScoped(_ => Rows(units));
            _rows = services.BuildServiceProvider();
            var followSet = new ObservationFollowSet(_rows.GetRequiredService<IServiceScopeFactory>(), router, optIns, store,
                localSessions, gate, Registry, wrapped, Time, metrics, NullLoggerFactory.Instance);
            var shares = new ObservationShareProvider(_ => Task.FromResult(1L), wrapped,
                Time, metrics, NullLogger<ObservationShareProvider>.Instance);
            Readers = new ObservationReaderService(mode, followSet, store, shares, hintBus, wrapped,
                Time, metrics, NullLogger<ObservationReaderService>.Instance);
            _factory = new ObservationSessionFactory(mode, wrapped, localSessions, Time, NullLoggerFactory.Instance,
                () => new ObservationReplicationServices(store, shares, gate, optIns, Readers, metrics,
                    new ObservationAppendHints(hintBus, wrapped, metrics, NullLogger<ObservationAppendHints>.Instance)));
        }

        public Plugin Plugin => _plugins[0];

        public Plugin SecondPlugin => _plugins[1];

        public Outage Outage { get; } = new();

        public IReadOnlyList<string> HandoverOutcomes() =>
            [.. _meters.Seen(ObservationMetrics.HandoverSeconds).Select(m => m.Tag("outcome"))];

        public double ReaderRounds(string kind) =>
            _meters.Seen(ObservationMetrics.ReaderRoundsTotal).Where(m => m.Tag("kind") == kind).Sum(m => m.Value);

        public double ReaderRoundsCaused(string cause) =>
            _meters.Seen(ObservationMetrics.ReaderRoundsTotal).Where(m => m.Tag("cause") == cause).Sum(m => m.Value);

        public double HintsPublished => _meters.Total(ObservationMetrics.HintsPublishedTotal);

        public Nudges Nudges { get; } = new();
        public SkippableTime Time { get; } = new();
        public RedisWorkloadSessionRegistry Registry { get; }
        public ObservationReaderService Readers { get; }

        public async Task StartAsync(bool reading)
        {
            await _listener.StartAsync(CancellationToken.None);
            if (reading) await StartReadingAsync();
        }

        public async Task StartReadingAsync()
        {
            _reading = true;
            await Readers.StartAsync(CancellationToken.None);
        }

        public Task<LiveSession> ConnectAsync(Adapter? device = null) => ConnectAsync(_units[0], _plugins[0], device);

        public Task<LiveSession> ConnectSecondAsync(Adapter? device = null) => ConnectAsync(_units[1], _plugins[1], device);

        private async Task<LiveSession> ConnectAsync(Unit unit, Plugin plugin, Adapter? device)
        {
            var adapter = device ?? unit.Device;
            var session = new LiveSession(unit.InstanceId, adapter, plugin, _options);
            adapter.ConnectTo(session);
            await Registry.RegisterAsync(session);
            var registration = await _factory.ReserveAsync(unit.InstanceId, session.SessionId, Time.GetTimestamp(),
                CancellationToken.None);
            var observation = await _factory.CreateAsync(registration,
                async ct => (await Registry.GetSessionAsync(unit.InstanceId, ct))?.SessionId == session.SessionId,
                reason => session.CloseAsync(reason).AsTask(), CancellationToken.None);
            session.Start(observation, Registry);
            _sessions.Add(session);
            return session;
        }

        public async Task KillAsync()
        {
            _killed = true;
            await _listener.StopAsync(CancellationToken.None);
            if (_reading) await Readers.StopAsync(CancellationToken.None);
            foreach (var session in _sessions) await session.KillAsync();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var plugin in _plugins) plugin.ReleaseHolds();
            if (!_killed)
            {
                foreach (var session in _sessions) await session.CloseAsync("test over");
                foreach (var session in _sessions) await session.Ended.WaitAsync(Deadline);
                await _listener.StopAsync(CancellationToken.None);
                if (_reading) await Readers.StopAsync(CancellationToken.None);
            }

            Readers.Dispose();
            await _rows.DisposeAsync();
            _redisBus.Dispose();
            _app.Dispose();
            _observation.Dispose();
            _meters.Dispose();
        }

        private static IWorkloadInstanceRepository Rows(IReadOnlyList<Unit> units)
        {
            var rows = Substitute.For<IWorkloadInstanceRepository>();
            rows.ListAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                [.. units.Select(unit => WorkloadInstance.Create(unit.InstanceId, unit.PluginInstanceId, ModuleId, WorkloadId,
                    DateTimeOffset.UnixEpoch))]));
            return rows;
        }
    }

    internal sealed class LiveSession : IWorkloadSessionHandle
    {
        public CancellationToken ClosingToken => CancellationToken.None;

        private readonly Adapter _adapter;
        private readonly Plugin _plugin;
        private readonly WorkloadObservationReplicationOptions _options;
        private readonly CancellationTokenSource _closing = new();
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _replies = new(StringComparer.Ordinal);
        private IObservationSession _observation = NoObservationSession.Instance;
        private long _lastAssignedQ;
        private string? _closeReason;
        private volatile bool _killed;

        public LiveSession(Guid instanceId, Adapter adapter, Plugin plugin, WorkloadObservationReplicationOptions options)
        {
            _adapter = adapter;
            _plugin = plugin;
            _options = options;
            InstanceId = instanceId;
            SessionId = Guid.NewGuid();
            Info = new WorkloadSessionInfo(instanceId, SessionId, "spec-hash", new ProtocolRange("1", "1"), "1.0.0", null, Now, Now);
        }

        public Guid InstanceId { get; }
        public Guid SessionId { get; }
        public WorkloadSessionInfo Info { get; }
        public string Tag => SessionId.ToString("N");
        public Task Ended => _ended.Task;
        public long LastAssignedQ => Interlocked.Read(ref _lastAssignedQ);

        public string? CloseReason => Volatile.Read(ref _closeReason);

        public void Start(IObservationSession observation, IWorkloadSessionRegistry registry)
        {
            _observation = observation;
            var run = observation.RunAsync(_closing.Token);
            _ = LifetimeAsync(run, registry);
        }

        public Task RepliedAsync(string commandId) => Reply(commandId).Task;

        public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default) => new(true);

        public ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default) => new(true);

        public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default)
        {
            Interlocked.CompareExchange(ref _closeReason, reason, null);
            try
            {
                _closing.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            return ValueTask.CompletedTask;
        }

        public async Task KillAsync()
        {
            _killed = true;
            await CloseAsync("killed");
            await Ended.WaitAsync(Deadline);
        }

        private async Task LifetimeAsync(Task run, IWorkloadSessionRegistry registry)
        {
            try
            {
                await ReceiveAsync(_closing.Token);
                if (_killed)
                {
                    await run;
                    return;
                }

                await registry.RemoveAsync(InstanceId, SessionId, CancellationToken.None);
                using var bound = new CancellationTokenSource(TimeSpan.FromMilliseconds(_options.CloseFlushMilliseconds) + TimeSpan.FromSeconds(5));
                await _observation.CloseAsync(bound.Token);
                await run;
                await _observation.DisposeAsync();
            }
            catch (Exception ex)
            {
                _ended.TrySetException(ex);
            }
            finally
            {
                _ended.TrySetResult();
            }
        }

        private TaskCompletionSource Reply(string commandId) =>
            _replies.GetOrAdd(commandId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        private async Task ReceiveAsync(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    var frame = await _adapter.NextAsync(this, token);
                    var q = _observation.Assign(frame, DateTimeOffset.UtcNow);
                    if (q > 0) Interlocked.Exchange(ref _lastAssignedQ, q);
                    if (await _observation.TryBufferAsync(frame, q, () => DispatchAsync(frame, q, token))) continue;
                    await DispatchAsync(frame, q, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        private async Task DispatchAsync(SessionEnvelope frame, long q, CancellationToken token)
        {
            var dispatched = false;
            try
            {
                if (frame.Type is SessionFrameType.CommandResponse)
                {
                    dispatched = true;
                    Reply(frame.MessageId).TrySetResult();
                    return;
                }

                using var lease = await _observation.EnterDispatchAsync(token);
                dispatched = true;
                await _plugin.IngestAsync(frame.MessageId);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            finally
            {
                if (dispatched) _observation.Completed(q);
                else _observation.Abandoned(q);
            }
        }
    }

    internal sealed class Adapter(int firstFrame = 1)
    {
        private readonly Lock _lock = new();
        private readonly List<SessionEnvelope> _frames = [];
        private readonly List<(string MessageId, Guid SessionId)> _acked = [];
        private LiveSession? _connected;
        private string? _closeOnTaking;
        private int _taken;
        private int _data = firstFrame - 1;
        private int _commands;
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static string Payload(int n) => $"{{\"n\":{n}}}";

        public int Acked
        {
            get { lock (_lock) return _acked.Count; }
        }

        public IReadOnlyList<string> AckedBy(LiveSession session)
        {
            lock (_lock) return [.. _acked.Where(a => a.SessionId == session.SessionId).Select(a => a.MessageId)];
        }

        public IReadOnlyList<string> AckedBefore()
        {
            lock (_lock) return [.. _acked.Where(a => a.SessionId != _connected?.SessionId).Select(a => a.MessageId)];
        }

        public void Emit(int count)
        {
            lock (_lock)
            {
                for (var i = 0; i < count; i++)
                {
                    var n = ++_data;
                    _frames.Add(new SessionEnvelope(Frame(n), SessionFrameType.Data,
                        JsonElement.Parse(Payload(n)), Kind));
                }
            }

            Changed();
        }

        public string Reply()
        {
            string id;
            lock (_lock)
            {
                id = $"r{++_commands}";
                _frames.Add(new SessionEnvelope(id, SessionFrameType.CommandResponse,
                    JsonElement.Parse("{\"ok\":true}"), null));
            }

            Changed();
            return id;
        }

        public void CloseOnTaking(string messageId)
        {
            Volatile.Write(ref _closeOnTaking, messageId);
        }

        public void ConnectTo(LiveSession session)
        {
            lock (_lock) _connected = session;
            Changed();
        }

        public async Task<SessionEnvelope> NextAsync(LiveSession session, CancellationToken ct)
        {
            while (true)
            {
                Task changed;
                SessionEnvelope? taken = null;
                lock (_lock)
                {
                    if (ReferenceEquals(_connected, session) && _taken < _frames.Count)
                    {
                        taken = _frames[_taken++];
                        if (taken.Type is SessionFrameType.Data) _acked.Add((taken.MessageId, session.SessionId));
                    }

                    changed = _changed.Task;
                }

                if (taken is not null)
                {
                    if (taken.MessageId == Volatile.Read(ref _closeOnTaking)) await session.CloseAsync("closed after the ack", ct);
                    return taken;
                }

                await changed.WaitAsync(ct);
            }
        }

        private void Changed()
        {
            TaskCompletionSource changed;
            lock (_lock)
            {
                changed = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            changed.TrySetResult();
        }
    }

    internal sealed class Plugin(TimeSpan delay, Adapter device) : IAdapterObservationConsumer, IAdapterObservationCheckpointSource
    {
        private readonly Lock _lock = new();
        private readonly SortedSet<int> _state = [];
        private readonly List<string> _delivered = [];
        private readonly List<string> _calls = [];
        private readonly List<string> _duplicates = [];
        private readonly HashSet<int> _mayRepeat = [];
        private readonly ConcurrentQueue<ObservationGapReason> _gaps = new();
        private Hold? _hold;
        private int _inside;
        private int _maxConcurrent;

        public IReadOnlyList<string> State
        {
            get { lock (_lock) return [.. _state.Select(Frame)]; }
        }

        public IReadOnlyList<string> Delivered
        {
            get { lock (_lock) return [.. _delivered]; }
        }

        public IReadOnlyList<string> Calls
        {
            get { lock (_lock) return [.. _calls]; }
        }

        public IReadOnlyList<string> Duplicates
        {
            get { lock (_lock) return [.. _duplicates]; }
        }

        public IReadOnlyList<ObservationGapReason> Gaps => [.. _gaps];

        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

        public IReadOnlySet<string> ObservedDataKinds { get; } = new HashSet<string> { Kind };

        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.None;

        public Hold HoldAt(string call)
        {
            var hold = new Hold(call);
            Volatile.Write(ref _hold, hold);
            return hold;
        }

        public void ReleaseHolds() => Volatile.Read(ref _hold)?.Release();

        public Task IngestAsync(string messageId) => CallAsync(() => Deliver("ingest", messageId));

        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) =>
            new(CallAsync(() => Deliver("observe", observation.MessageId)));

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) =>
            new(CallAsync(() =>
            {
                _gaps.Enqueue(gap.Reason);
                lock (_lock) _calls.Add($"gap:{gap.Reason}");
                if (gap.Reason != ObservationGapReason.OwnerIncomplete) return;
                lock (_lock)
                {
                    foreach (var n in device.AckedBefore().Select(Number))
                        if (_state.Add(n)) _mayRepeat.Add(n);
                }
            }));

        public async ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct)
        {
            string json = null!;
            await CallAsync(() =>
            {
                lock (_lock)
                {
                    json = JsonSerializer.Serialize(_state);
                    _calls.Add($"create:{_state.Count}");
                }
            });
            return new AdapterObservationCheckpoint(json, Complete: true);
        }

        public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct) =>
            new(CallAsync(() =>
            {
                var restored = JsonSerializer.Deserialize<List<int>>(checkpointJson)!;
                lock (_lock)
                {
                    _calls.Add($"restore:{restored.Count}");
                    _state.Clear();
                    _state.UnionWith(restored);
                    _mayRepeat.Clear();
                    _mayRepeat.UnionWith(restored);
                }
            }));

        private static int Number(string messageId) => int.Parse(messageId.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture);

        private string Deliver(string path, string messageId)
        {
            lock (_lock)
            {
                var call = $"{path}:{messageId}";
                _delivered.Add(call);
                _calls.Add(call);
                var n = Number(messageId);
                if (!_state.Add(n) && !_mayRepeat.Remove(n)) _duplicates.Add(call);
                _mayRepeat.Remove(n);
                return call;
            }
        }

        private Task CallAsync(Action body) => CallAsync(() =>
        {
            body();
            return null;
        });

        private async Task CallAsync(Func<string?> body)
        {
            var inside = Interlocked.Increment(ref _inside);
            int seen;
            while (inside > (seen = Volatile.Read(ref _maxConcurrent))
                   && Interlocked.CompareExchange(ref _maxConcurrent, inside, seen) != seen)
            {
            }

            try
            {
                var call = body();
                if (call is not null && Volatile.Read(ref _hold) is { } hold) await hold.EnterAsync(call);
                if (delay > TimeSpan.Zero) await Task.Delay(delay);
                else await Task.Yield();
            }
            finally
            {
                Interlocked.Decrement(ref _inside);
            }
        }
    }

    internal sealed class Outage
    {
        public volatile bool Broken;
        private volatile string? _blocked;

        public void Block(string operation) => _blocked = operation;

        internal bool Cuts() => Broken || (_blocked is { } operation && Inside(operation));

        private static bool Inside(string operation) =>
            new System.Diagnostics.StackTrace(false).GetFrames()
                .Any(frame => frame.GetMethod()?.DeclaringType?.Name.Contains(operation, StringComparison.Ordinal) == true);
    }

    internal sealed class Hold(string call)
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        internal Task EnterAsync(string entered)
        {
            if (!string.Equals(entered, call, StringComparison.Ordinal)) return Task.CompletedTask;
            _reached.TrySetResult();
            return _released.Task;
        }
    }

    internal sealed class Nudges
    {
        private int _dropped;
        private int _hints;

        public volatile bool DropTerminate;
        public volatile bool DropObservationHints;

        public int Dropped => Volatile.Read(ref _dropped);

        public int Hints => Volatile.Read(ref _hints);

        internal bool Drops(string channel)
        {
            if (string.Equals(channel, ClusterChannels.ObservationAppended, StringComparison.Ordinal))
                Interlocked.Increment(ref _hints);
            var dropped = (DropTerminate
                           && string.Equals(channel, ClusterChannels.GatewaySessionTerminate, StringComparison.Ordinal))
                          || (DropObservationHints
                              && string.Equals(channel, ClusterChannels.ObservationAppended, StringComparison.Ordinal));
            if (dropped) Interlocked.Increment(ref _dropped);
            return dropped;
        }
    }

    private sealed class LossyBus(IWorkloadClusterBus inner, Nudges nudges) : IWorkloadClusterBus
    {
        public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            nudges.Drops(channel) ? Task.CompletedTask : inner.PublishAsync(channel, payload, cancellationToken);

        public IDisposable Subscribe<T>(string channel, Func<T, CancellationToken, Task> handler,
            Func<CancellationToken, Task>? onReconcile = null) => inner.Subscribe(channel, handler, onReconcile);
    }

    private sealed class LossyHintBus(IClusterBus inner, Nudges nudges) : IClusterBus
    {
        public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            nudges.Drops(channel) ? Task.CompletedTask : inner.PublishAsync(channel, payload, cancellationToken);
        public Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            nudges.Drops(channel) ? Task.FromResult(0L) : inner.PublishCountedAsync(channel, payload, cancellationToken);

        public IDisposable Subscribe<T>(string channel, Func<T, CancellationToken, Task> handler,
            Func<CancellationToken, Task>? onReconcile = null) => inner.Subscribe(channel, handler, onReconcile);
    }

    internal sealed class SkippableTime : TimeProvider
    {
        private long _offset;
        private long _wallOffsetTicks;

        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _offset);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Interlocked.Read(ref _wallOffsetTicks));

        public TimeSpan Skipped => TimeSpan.FromSeconds(Interlocked.Read(ref _offset) / (double)TimestampFrequency);

        public void Skip(TimeSpan by) => Interlocked.Add(ref _offset, (long)(by.TotalSeconds * TimestampFrequency));

        public void SkipWallClock(TimeSpan by) => Interlocked.Add(ref _wallOffsetTicks, by.Ticks);
    }

    private sealed class Targets(IReadOnlyList<Unit> units) : IWorkloadDeviceIngestionResolver
    {
        public long LifecycleGenerationOf(Guid moduleInstanceId) => 0;

        private readonly IDeviceEventSink _sink = Substitute.For<IDeviceEventSink>();

        public ValueTask<IDeviceEventSink?> ResolveAsync(Guid workloadInstanceId, CancellationToken cancellationToken = default) =>
            new(Find(workloadInstanceId) is null ? null : _sink);

        public ValueTask<WorkloadIngestionTarget?> ResolveTargetAsync(Guid workloadInstanceId,
            CancellationToken cancellationToken = default) =>
            new(Find(workloadInstanceId) is { } unit
                ? new WorkloadIngestionTarget(_sink, unit.PluginInstanceId, ModuleId, WorkloadId)
                : null);

        private Unit? Find(Guid workloadInstanceId) => units.FirstOrDefault(unit => unit.InstanceId == workloadInstanceId);
    }

    private sealed class Router(IReadOnlyDictionary<Guid, Plugin> plugins) : IPluginDataFrameRouter
    {
        public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId) => null;

        public bool IsInstanceLoaded(Guid pluginInstanceId) => plugins.ContainsKey(pluginInstanceId);

        public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId) => null;

        public IAdapterObservationConsumer? ResolveObservationConsumer(Guid pluginInstanceId) =>
            plugins.GetValueOrDefault(pluginInstanceId);

        public Reeve.Infrastructure.Plugins.PluginIncarnation? ResolvePluginIncarnation(Guid pluginInstanceId) =>
            plugins.TryGetValue(pluginInstanceId, out var plugin)
                ? new Reeve.Infrastructure.Plugins.PluginIncarnation(ObservationTestPlugin.Of(plugin, plugin), 1)
                : null;

        public string? GetPluginVersion(Guid pluginInstanceId) => PluginVersion;
    }

    private sealed class StubClock(DateTimeOffset now) : ISystemClock, IWorkloadClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class NoOpMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) => new(options);
        public void Dispose() { }
    }
}
