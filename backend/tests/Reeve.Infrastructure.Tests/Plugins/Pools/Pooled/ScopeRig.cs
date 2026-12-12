using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions;
using Reeve.PluginHost;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class ScopeRig : IAsyncDisposable
{
    public const string TypeId = "scope.fixture";

    public const string EchoTarget = "test.echo";

    public const int SessionHeartbeatSeconds = 30;

    internal const int ExtraPoolNumber = 100;

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ILoggerFactory loggers;
    private readonly ObservedReplicas replicas;
    private readonly TaskCompletionSource<PoolReplica> published = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CountingSignals signals = new();
    private readonly List<string> files = [];
    private readonly List<PooledScope> opened = [];
    private readonly TaskCompletionSource<TypeReleaseRequest> firstRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Action<PoolSession>? extraTargets;
    private readonly IPoolHostEndpoints[] endpoints;
    private readonly List<ExtraPool> extras = [];
    private readonly ScopePoolSource source;
    private PoolConnection connection = null!;

    private ScopeRig(PooledEgressParts parts, Action<PoolSession>? extraTargets, int cacheMaxEntries, ScopeSource scopeSource, DefaultPoolLaunch launch)
    {
        this.extraTargets = extraTargets;
        Parts = parts;
        Cleanup = new RecordingCleanup();
        Handles = new PooledHandles(new FakeTimeProvider(), NullLogger<PooledHandles>.Instance);
        Bindings = new PooledBindings([parts.Grants, Cleanup, Handles], NullLogger<PooledBindings>.Instance);
        loggers = LoggerFactory.Create(builder => builder.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        ScopePoolSource? poolSource = null;
        replicas = new ObservedReplicas(() => poolSource!.Directory, target => CallFault?.Invoke(target));
        ScopeWaits = new CountingReplicas(replicas);
        var launches = TestPoolLaunches.Of(launch);
        var calls = new PoolCalls(() => replicas, launches);
        var leases = new PooledLeases(calls, Options.Create(new ClusterMutexOptions()), new FakeTimeProvider(), NullLogger<PooledLeases>.Instance, Lifetime);
        var hostEndpoints = new HostEndpoints(Bindings, NullLogger<HostEndpoints>.Instance);
        ReplicaWaits = new CountingReplicas(replicas);
        Arms = new PooledTriggerArms(() => ReplicaWaits, Reloader, Lifetime, NullLogger<PooledTriggerArms>.Instance);
        endpoints =
        [
            new LeaseHostEndpoints(hostEndpoints, leases),
            new DataHostEndpoints(hostEndpoints, Bindings),
            new DeviceHostEndpoints(hostEndpoints),
            new StorageHostEndpoints(hostEndpoints, Handles),
            new BlockHostEndpoints(hostEndpoints, Handles),
            new TriggerHostEndpoints(hostEndpoints, Arms),
        ];
        source = poolSource = scopeSource == ScopeSource.Connecting ? new ConnectingScopePool(endpoints, Lifetime) : new LaunchedScopePool(endpoints);
        Failures = calls.Failures;
        Launches = launches;
        Scopes = new PooledScopes(Verification, PooledFactories.Hashes, new PoolFileOffers(FileLists, launches, NullLogger<PoolFileOffers>.Instance), ScopeWaits, replicas, Assignments, calls, Bindings, parts.Access, Options.Create(new PluginsOptions { CacheMaxEntries = cacheMaxEntries }), loggers.CreateLogger<PooledScopes>());
    }

    public PoolFailures Failures { get; }

    public PoolLaunches Launches { get; }

    public PoolReplicaDirectory Directory => source.Directory;

    public IExternalPoolSessions Sessions => Connecting.Sessions;

    public FaultingTypeVerification Verification { get; } = new();

    public FakeFileLists FileLists { get; } = new();

    public FakeHostLifetime Lifetime { get; } = new();

    public AutomationTriggerReloader Reloader { get; } = new();

    public PooledTriggerArms Arms { get; }

    public CountingReplicas ReplicaWaits { get; }

    public CountingReplicas ScopeWaits { get; }

    public FixedPoolAssignments Assignments { get; } = new();

    public IPoolReplicas Replicas => replicas;

    public ILoggerFactory Loggers => loggers;

    public PooledEgressParts Parts { get; }

    public RecordingCleanup Cleanup { get; }

    public PooledBindings Bindings { get; }

    public PooledHandles Handles { get; }

    public PooledScopes Scopes { get; }

    public RecordingLoggerProvider Logs { get; } = new();

    public ObservedTimeProvider Time => source.Time;

    public FakePool Pool { get; private set; } = null!;

    public FakePoolProcess Process { get; private set; } = null!;

    public PoolReplica Replica { get; private set; } = null!;

    public Func<OpenScopeRequest, CancellationToken, Task>? OnOpen { get; set; }

    public Func<ScopeRef, CancellationToken, Task>? OnClose { get; set; }

    public Func<string, Exception?>? CallFault { get; set; }

    public Func<BlockExecuteRequest, PoolRequestContext, CancellationToken, Task<BlockExecuteResponse>>? OnExecute { get; set; }

    public bool FailOpen { get; set; }

    public bool FailClose { get; set; }

    public bool FailRelease { get; set; }

    public ConcurrentQueue<(int Pool, string Target, string? Binding)> Reached { get; } = new();

    public ConcurrentQueue<OpenScopeRequest> Opened { get; } = new();

    public ConcurrentQueue<ScopeRef> Closed { get; } = new();

    public ConcurrentQueue<BlockExecuteRequest> Executed { get; } = new();

    public ConcurrentQueue<TypeReleaseRequest> Released { get; } = new();

    public ConcurrentQueue<(string PoolId, TypeReleaseRequest Request)> ReleasedIn { get; } = new();

    public ConcurrentQueue<(string PoolId, Guid BindingId)> OpenedIn { get; } = new();

    public Task<TypeReleaseRequest> FirstRelease => firstRelease.Task;

    public RecordingPoolCaller CallerOf(PoolReplica replica) => replicas.CallerOf(replica.ReplicaId);

    public RecordingPoolCaller Calls => CallerOf(Replica);

    public static PooledScopes IdleScopes(IPoolReplicas replicas) =>
        new(
            InertTypeVerification.Instance, PooledFactories.Hashes, InertFileOffers.Instance, replicas, new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System), new FixedPoolAssignments(), new PoolCalls(() => replicas, TestPoolLaunches.Child()), new PooledBindings(),
            PooledEgressParts.WithoutGates, Options.Create(new PluginsOptions()), NullLogger<PooledScopes>.Instance);

    public ExtraPool AddPool(string poolId)
    {
        var extra = new ExtraPool(poolId, this);
        extras.Add(extra);
        return extra;
    }

    public static Task<ScopeRig> StartAsync() => StartAsync(null);

    public static async Task<ScopeRig> StartAsync(Action<PoolSession>? extraTargets) => await StartAsync(extraTargets, new PluginsOptions().CacheMaxEntries);

    public static async Task<ScopeRig> StartAsync(Action<PoolSession>? extraTargets, int cacheMaxEntries) =>
        await StartAsync(extraTargets, cacheMaxEntries, ScopeSource.Launched, DefaultPoolLaunch.Child);

    public static async Task<ScopeRig> StartAsync(ScopeSource scopeSource, Action<PoolSession>? extraTargets = null, int? cacheMaxEntries = null, PoolEgressProxyOptions? egressSection = null) =>
        await StartAsync(extraTargets, cacheMaxEntries ?? new PluginsOptions().CacheMaxEntries, scopeSource, scopeSource == ScopeSource.Connecting ? DefaultPoolLaunch.None : DefaultPoolLaunch.Child, egressSection);

    public static PoolEgressProxyOptions AdvertisedEgressSection() =>
        new() { ListenAddress = "127.0.0.1", Port = 0, AdvertisedHost = "egress.pools.test" };

    private static async Task<ScopeRig> StartAsync(Action<PoolSession>? extraTargets, int cacheMaxEntries, ScopeSource scopeSource, DefaultPoolLaunch launch, PoolEgressProxyOptions? egressSection = null)
    {
        var rig = new ScopeRig(await PooledEgressParts.StartAsync(egressSection, launches: TestPoolLaunches.Of(launch)), extraTargets, cacheMaxEntries, scopeSource, launch);
        await rig.source.StartAsync();
        await rig.PublishAsync(1);
        return rig;
    }

    private ConnectingScopePool Connecting =>
        source as ConnectingScopePool ?? throw new InvalidOperationException("The rig's pool is launched; a pool that connects is lost, passes its grace and is replaced only on a rig started with ScopeSource.Connecting.");

    public async Task PublishAsync(int launchNumber)
    {
        connection = await source.PublishAsync(launchNumber, session => RegisterHandlers(session, launchNumber, PoolIds.Default));
        Process = connection.Process;
        Pool = connection.Pool;
        Replica = replicas.Find(connection.Replica.ReplicaId)!;
    }

    private void RefuseOnConnecting()
    {
        if (source is ConnectingScopePool)
        {
            throw new InvalidOperationException("A pool that connects is lost with LosePoolAsync, replaced after PassGraceAsync with ConnectNewPoolAsync; nobody relaunches it.");
        }
    }

    public Task LosePoolAsync() => Connecting.LoseAsync(connection);

    public Task PassGraceAsync() => Connecting.PassGraceAsync(connection);

    public async Task ConnectNewPoolAsync(int launchNumber)
    {
        _ = Connecting;
        await PublishAsync(launchNumber);
    }

    public async Task LoseReplicaAsync()
    {
        RefuseOnConnecting();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Replica.Lost.Register(() => lost.TrySetResult());
        Process.ClosePoolSide();
        await lost.Task.WaitAsync(HangGuard);
    }

    public async Task RelaunchAsync(int launchNumber)
    {
        RefuseOnConnecting();
        await LoseReplicaAsync();
        await Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1);
        Time.Advance(TimeSpan.FromSeconds(1));
        await PublishAsync(launchNumber);
    }

    public PooledScopeRequest RequestFor(IPluginHostServices? host = null, string typeId = TypeId, string? assemblyPath = null, Guid? subjectId = null) =>
        PooledFactories.ScopeRequest(typeId, assemblyPath ?? NewAssembly([1, 2, 3]), subjectId ?? Guid.NewGuid(), host ?? PoolHostFakes.Create().Host);

    public string NewAssembly(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"scope-fixture-{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(path, content);
        files.Add(path);
        return path;
    }

    public async Task<PooledScope> OpenAsync(PooledScopeRequest? request = null)
    {
        var scope = await Scopes.OpenAsync(request ?? RequestFor(), CancellationToken.None).WaitAsync(HangGuard);
        lock (opened)
        {
            opened.Add(scope);
        }

        return scope;
    }

    public static Task CloseAsync(PooledScope scope) => scope.DisposeAsync().AsTask().WaitAsync(HangGuard);

    public Task<JsonElement> HostCallAsync<TRequest>(string target, TRequest request, JsonTypeInfo<TRequest> info, Guid bindingId) =>
        Pool.CallHostAsync(target, JsonSerializer.SerializeToElement(request, info), BindingMeta.Of(bindingId)).WaitAsync(HangGuard);

    public Task WaitForOpenedAsync(int count) => signals.WaitAsync("open", count);

    public Task WaitForClosedAsync(int count) => signals.WaitAsync("close", count);

    public Task WaitForExecutedAsync(int count) => signals.WaitAsync("execute", count);

    public async ValueTask DisposeAsync()
    {
        Pool.ReleaseParked(64);
        PooledScope[] scopes;
        lock (opened)
        {
            scopes = [.. opened];
        }

        foreach (var scope in scopes)
        {
            await CloseAsync(scope);
        }

        foreach (var extra in extras)
        {
            await extra.DisposeAsync();
        }

        Lifetime.Stop();
        await source.DisposeAsync();
        Lifetime.Dispose();
        await Handles.DisposeAsync();
        await Parts.DisposeAsync();
        loggers.Dispose();
        foreach (var file in files)
        {
            File.Delete(file);
        }
    }

    private void RegisterHandlers(PoolSession session, int poolNumber, string poolId)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        session.Handle(ScopeTargets.Open, PoolPluginJson.Default.OpenScopeRequest, empty, async (request, _, cancellationToken) =>
        {
            Opened.Enqueue(request);
            OpenedIn.Enqueue((poolId, request.BindingId));
            signals.Raise("open");
            if (OnOpen is { } hook)
            {
                await hook(request, cancellationToken);
            }

            return FailOpen ? throw new PoolCallException("plugin_failed", "The fixture refuses to open.") : new PoolEmpty();
        });
        session.Handle(ScopeTargets.Close, PoolPluginJson.Default.ScopeRef, empty, async (request, _, cancellationToken) =>
        {
            Closed.Enqueue(request);
            signals.Raise("close");
            if (OnClose is { } hook)
            {
                await hook(request, cancellationToken);
            }

            return FailClose ? throw new PoolCallException("plugin_failed", "The fixture refuses to close.") : new PoolEmpty();
        });
        session.Handle(ScopeTargets.Release, PoolPluginJson.Default.TypeReleaseRequest, empty, (request, _, _) =>
        {
            Released.Enqueue(request);
            ReleasedIn.Enqueue((poolId, request));
            firstRelease.TrySetResult(request);
            return FailRelease ? throw new PoolCallException("plugin_failed", "The fixture refuses to release.") : Task.FromResult(new PoolEmpty());
        });
        session.Handle(BlockTargets.Execute, PoolPluginJson.Default.BlockExecuteRequest, PoolPluginJson.Default.BlockExecuteResponse, async (request, context, cancellationToken) =>
        {
            Executed.Enqueue(request);
            signals.Raise("execute");
            return OnExecute is { } hook
                ? await hook(request, context, cancellationToken)
                : new BlockExecuteResponse(new Dictionary<string, JsonElement>());
        });
        session.Handle(EchoTarget, empty, empty, (_, context, _) =>
        {
            Reached.Enqueue((poolNumber, EchoTarget, context.Meta.GetValueOrDefault(PoolRequestMeta.Binding)));
            return Task.FromResult(new PoolEmpty());
        });
        extraTargets?.Invoke(session);
    }

    internal sealed class ExtraPool(string poolId, ScopeRig rig) : IAsyncDisposable
    {
        private readonly PoolReplicaId replicaId = PoolReplicaId.New();
        private FakePoolProcess? process;
        private FakePool? pool;
        private PoolSession? session;
        private GatedPoolCaller? caller;
        private PoolPublication? publication;
        private CancellationTokenSource? stop;
        private CancellationTokenSource? lost;
        private Task<PoolSessionEnd>? run;
        private PoolConnection? connection;

        public string PoolId => poolId;

        public PoolReplica Replica { get; private set; } = null!;

        public RecordingPoolCaller Calls => rig.CallerOf(Replica);

        public async Task PublishAsync()
        {
            if (rig.source is ConnectingScopePool connecting)
            {
                connection = await connecting.ConnectAsync(poolId, poolSession => rig.RegisterHandlers(poolSession, ExtraPoolNumber, poolId));
                Replica = rig.replicas.Find(connection.Replica.ReplicaId)!;
                return;
            }

            process = new FakePoolProcess(new PoolLaunchRequest(poolId, replicaId, "Reeve.PluginHost.dll"), _ => { }, Environment.ProcessId);
            var accepting = PoolHandshake.AcceptAsync(process.FromPool, process.ToPool, PoolBuild.Current, SessionHeartbeatSeconds, _ => null, TimeProvider.System, CancellationToken.None);
            pool = await FakePool.ConnectAsync(process, replicaId.Value, poolId, register: poolSession => rig.RegisterHandlers(poolSession, ExtraPoolNumber, poolId)).WaitAsync(HangGuard);
            (await accepting.WaitAsync(HangGuard)).Accepted.Should().BeTrue();
            var heartbeat = TimeSpan.FromSeconds(SessionHeartbeatSeconds);
            session = new PoolSession(process.FromPool, process.ToPool, new PoolSessionOptions { HeartbeatInterval = heartbeat, LivenessTimeout = heartbeat * 3 }, rig.Time, NullLogger.Instance);
            foreach (var endpoint in rig.endpoints)
            {
                endpoint.Register(session, replicaId);
            }

            stop = new CancellationTokenSource();
            lost = new CancellationTokenSource();
            _ = session.Ended.Register(() => lost.Cancel());
            run = session.RunAsync(stop.Token);
            caller = new GatedPoolCaller(session, rig.Time);
            publication = rig.source.Directory.Publish(new PoolReplica(poolId, replicaId, process.ProcessId, caller, lost.Token), _ => { }, session.Ended);
            Replica = rig.replicas.Find(replicaId)!;
        }

        public async Task LoseAsync()
        {
            if (connection is not null)
            {
                await rig.Connecting.LoseAsync(connection);
                return;
            }

            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Replica.Lost.Register(() => ended.TrySetResult());
            process!.ClosePoolSide();
            await ended.Task.WaitAsync(HangGuard);
        }

        public Task PassGraceAsync() => rig.Connecting.PassGraceAsync(connection ?? throw new InvalidOperationException($"Pool '{poolId}' is not published."));

        public async ValueTask DisposeAsync()
        {
            if (connection is not null)
            {
                connection.Pool.ReleaseParked(64);
                return;
            }

            if (process is null)
            {
                return;
            }

            pool!.ReleaseParked(64);
            publication!.Dispose();
            await stop!.CancelAsync();
            await run!.WaitAsync(HangGuard);
            await pool.StopAsync();
            caller!.Dispose();
            await session!.DisposeAsync();
            await process.DisposeAsync();
            stop.Dispose();
            lost!.Dispose();
        }
    }

    internal sealed class CountingReplicas(IPoolReplicas inner) : IPoolReplicas
    {
        private int waits;

        private readonly ConcurrentDictionary<string, TaskCompletionSource> holds = new(StringComparer.Ordinal);
        private readonly object gate = new();
        private readonly List<(int Count, TaskCompletionSource Signal)> waiters = [];
        private readonly ConcurrentQueue<Task<PoolReplica>> returned = new();
        private readonly ConcurrentQueue<(string PoolId, Task<PoolReplica> Wait)> returnedByPool = new();

        public IReadOnlyCollection<Task<PoolReplica>> Returned => returned;

        public IReadOnlyList<Task<PoolReplica>> ReturnedFor(string poolId) =>
            [.. returnedByPool.Where(entry => entry.PoolId == poolId).Select(entry => entry.Wait)];

        public int Waits => Volatile.Read(ref waits);

        public Action HoldWaitsFor(string poolId)
        {
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            holds[poolId] = hold;
            return () => hold.TrySetResult();
        }

        public Task WaitedAsync(int count)
        {
            lock (gate)
            {
                if (Waits >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((count, signal));
                return signal.Task.WaitAsync(HangGuard);
            }
        }

        public PoolReplica? TryGetLocal(string poolId) => inner.TryGetLocal(poolId);

        public PoolReplica? Find(PoolReplicaId replicaId) => inner.Find(replicaId);

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
        {
            var wait = holds.TryGetValue(poolId, out var hold)
                ? WaitAfterAsync(hold.Task, poolId, cancellationToken)
                : inner.WaitForLocalAsync(poolId, cancellationToken);
            returned.Enqueue(wait);
            returnedByPool.Enqueue((poolId, wait));
            lock (gate)
            {
                var reached = Interlocked.Increment(ref waits);
                foreach (var waiter in waiters.Where(waiter => reached >= waiter.Count).ToList())
                {
                    waiters.Remove(waiter);
                    waiter.Signal.TrySetResult();
                }
            }

            return wait;
        }

        public void Abandon(PoolReplicaId replicaId, string reason) => inner.Abandon(replicaId, reason);

        private async Task<PoolReplica> WaitAfterAsync(Task release, string poolId, CancellationToken cancellationToken)
        {
            await release.WaitAsync(HangGuard, cancellationToken).ConfigureAwait(false);
            return await inner.WaitForLocalAsync(poolId, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class ObservedReplicas(Func<PoolReplicaDirectory> inner, Func<string, Exception?> fault) : IPoolReplicas, IPoolPublications
    {
        private readonly object gate = new();
        private readonly Dictionary<PoolReplicaId, RecordingPoolCaller> callers = [];

        public RecordingPoolCaller CallerOf(PoolReplicaId replicaId)
        {
            lock (gate)
            {
                return callers[replicaId];
            }
        }

        public IReadOnlyList<PoolReplica> Published => [.. inner().Published.Select(replica => Observe(replica)!)];

        public IDisposable Observe(Action<PoolReplica> published) =>
            inner().Observe(replica => published(Observe(replica)!));

        public PoolReplica? TryGetLocal(string poolId) => Observe(inner().TryGetLocal(poolId));

        public PoolReplica? Find(PoolReplicaId replicaId) => Observe(inner().Find(replicaId));

        public async Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) =>
            Observe(await inner().WaitForLocalAsync(poolId, cancellationToken))!;

        public void Abandon(PoolReplicaId replicaId, string reason) => inner().Abandon(replicaId, reason);

        private PoolReplica? Observe(PoolReplica? replica)
        {
            if (replica is null)
            {
                return null;
            }

            lock (gate)
            {
                if (!callers.TryGetValue(replica.ReplicaId, out var caller))
                {
                    callers[replica.ReplicaId] = caller = new RecordingPoolCaller(new FaultingCaller(replica.Caller, fault));
                }

                return replica with { Caller = caller };
            }
        }
    }

    private sealed class FaultingCaller(IPoolCaller inner, Func<string, Exception?> fault) : IPoolCaller
    {
        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken) =>
            fault(target) is { } exception
                ? Task.FromException<TResponse>(exception)
                : inner.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken);
    }

    private sealed class CountingSignals
    {
        private readonly object gate = new();
        private readonly Dictionary<string, int> counts = [];
        private readonly List<(string Name, int Count, TaskCompletionSource Signal)> waiters = [];

        public void Raise(string name)
        {
            lock (gate)
            {
                counts[name] = counts.GetValueOrDefault(name) + 1;
                foreach (var waiter in waiters.Where(waiter => waiter.Name == name && counts[name] >= waiter.Count).ToList())
                {
                    waiters.Remove(waiter);
                    waiter.Signal.TrySetResult();
                }
            }
        }

        public Task WaitAsync(string name, int count)
        {
            lock (gate)
            {
                if (counts.GetValueOrDefault(name) >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((name, count, signal));
                return signal.Task.WaitAsync(HangGuard);
            }
        }
    }
}
