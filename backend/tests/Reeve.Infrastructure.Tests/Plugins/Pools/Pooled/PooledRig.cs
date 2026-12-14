using Reeve.PluginPackaging.Loading;
using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using NSubstitute;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class PooledRig : IAsyncDisposable
{
    public const string FixtureTypeId = "pool-fixture";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly CancellationTokenSource lost = new();
    private readonly FixedReplicas fixedReplicas;
    private readonly WiredPool main;
    private readonly List<ProbeFile> probes = [];
    private readonly List<string> gates = [];
    private readonly List<ExtraPool> extras = [];
    private readonly string mainFilesRoot = Path.Combine(Path.GetTempPath(), "pooled-rig-files-" + Guid.NewGuid().ToString("N"));
    private readonly HashSet<Guid> hungInstances = [];
    private bool copiesEndedBeforeTeardown;
    private bool plugsHang;

    private PooledRig(
        PoolSessionOptions? sessionOptions, IPooledBindingCleanup? cleanup, Func<PooledRig, IEnumerable<IPoolHostEndpoints>>? hostSets,
        IPoolHostRule? poolHostRule, PluginRegistry? registry)
    {
        Handles = new PooledHandles(Time, NullLogger<PooledHandles>.Instance);
        Bindings = new PooledBindings(cleanup is null ? [Handles] : [Handles, cleanup], NullLogger<PooledBindings>.Instance);
        Pair = new SessionPair(sessionOptions, Time);
        HostRule = poolHostRule ?? FixedPoolHostRule.Never();
        var mainFiles = PoolFileDirectory.Resolve(PoolIds.Default, mainFilesRoot);
        mainFiles.Prepare();
        main = new WiredPool(Pair, HostTime, ReplicaId, Time, Bindings, BackendLog, FeedSubscribes.Enqueue, HostRule, () => Registry, mainFiles);
        new PluginFilesHostEndpoints(Offers, NullLogger<PluginFilesHostEndpoints>.Instance).Register(Pair.A, ReplicaId);
        var mainReplica = new PoolReplica(PoolIds.Default, ReplicaId, Environment.ProcessId, main.Calls, lost.Token);
        main.Calls.Prepare = (request, token) => OfferedAsync(mainReplica, request, token);
        fixedReplicas = new FixedReplicas(mainReplica);
        Descriptor = new PluginTypeDescriber().Describe(PoolFixtureAssemblies.PathOf("PluginForPool"), FixtureTypeId);
        Factory = FactoryOf(Descriptor);
        Registry = registry ?? RegistryOf(Factory);
        foreach (var endpoints in hostSets?.Invoke(this) ?? [])
        {
            endpoints.Register(Pair.A, ReplicaId);
        }
    }

    internal async ValueTask<object> OfferedAsync(PoolReplica replica, object request, CancellationToken cancellationToken)
    {
        switch (request)
        {
            case CreateInstanceRequest create when NeedsOffer(create.Grant.FilesDigest, create.Grant.AssemblyPath):
                return create with { Grant = await GrantOfferedAsync(replica, create.Grant, cancellationToken) };
            case OpenScopeRequest open when NeedsOffer(open.Grant.FilesDigest, open.Grant.AssemblyPath):
                return open with { Grant = await GrantOfferedAsync(replica, open.Grant, cancellationToken) };
            case DescribeTypeRequest describe when NeedsOffer(describe.FilesDigest, describe.AssemblyPath):
                var offer = await Offers.ForAsync(replica, describe.PluginTypeId, describe.AssemblyPath, cancellationToken);
                return describe with { AssemblyPath = offer.AssemblyPath, FilesDigest = offer.FilesDigest };
            default:
                return request;
        }
    }

    private static bool NeedsOffer(string? digest, string assemblyPath) => digest is null && Path.IsPathRooted(assemblyPath);

    private async ValueTask<ScopeGrant> GrantOfferedAsync(PoolReplica replica, ScopeGrant grant, CancellationToken cancellationToken)
    {
        var offer = await Offers.ForAsync(replica, grant.PluginTypeId, grant.AssemblyPath, cancellationToken);
        return grant with { AssemblyPath = offer.AssemblyPath, FilesDigest = offer.FilesDigest };
    }

    public bool CopiesEndedBeforeTeardown => Volatile.Read(ref copiesEndedBeforeTeardown);

    public ConcurrentQueue<FeedSubscribeRequest> FeedSubscribes { get; } = new();

    public RecordingLogger<HostEndpoints> BackendLog { get; } = new();

    public RecordingPoolCaller PoolCalls => main.PoolCalls;

    public ObservedTimeProvider Time { get; } = new();

    public ObservedTimeProvider HostTime { get; } = new();

    public PooledHandles Handles { get; }

    public PooledBindings Bindings { get; }

    public PoolReplicaId ReplicaId { get; } = PoolReplicaId.New();

    public PoolFileOffers Offers { get; } = new(
        new PluginFileLists(NullLogger<PluginFileLists>.Instance, new PluginFileHashCache()), TestPoolLaunches.None(), NullLogger<PoolFileOffers>.Instance);

    public SessionPair Pair { get; }

    public PoolInstanceHost Host => main.Host;

    public RecordingPoolCaller Calls => main.Calls;

    public IPoolReplicas Replicas => fixedReplicas;

    public FixedPoolAssignments Assignments { get; } = FixedPoolAssignments.Placing(FixedPoolAssignments.FixtureTypeIds);

    public RecordingTypeVerification Verifications { get; } = new();

    public async Task<ExtraPool> AddPoolAsync(string poolId)
    {
        var extra = await PreparePoolAsync(poolId);
        Publish(extra);
        return extra;
    }

    public async Task<ExtraPool> PreparePoolAsync(string poolId)
    {
        var extra = new ExtraPool(poolId, this);
        await extra.Pair.StartAsync();
        extras.Add(extra);
        return extra;
    }

    public void Publish(ExtraPool extra) => fixedReplicas.Add(extra.Replica);

    public IPoolPublications Publications => fixedReplicas;

    public PluginTypeDescriptor Descriptor { get; }

    public PooledPluginFactory Factory { get; }

    public IPoolHostRule HostRule { get; }

    public PluginRegistry Registry { get; private set; } = null!;

    public PooledPluginFactory FactoryOf(PluginTypeDescriptor descriptor, IPooledTypeVerification? verification = null) =>
        PooledFactories.Of(descriptor, PoolFixtureAssemblies.PathOf("PluginForPool"), Replicas, new PoolCalls(() => Replicas, TestPoolLaunches.Child()), Bindings, Time, PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, TimeSpan.FromSeconds(3), PooledTestBudgets.Defaults, Handles, 10_000, assignments: Assignments, verification: verification ?? Verifications, offers: Offers);

    public static async Task<PooledRig> StartAsync(
        PoolSessionOptions? sessionOptions = null, IPooledBindingCleanup? cleanup = null, Func<PooledRig, IEnumerable<IPoolHostEndpoints>>? hostSets = null,
        IPoolHostRule? poolHostRule = null, PluginRegistry? registry = null)
    {
        var rig = new PooledRig(sessionOptions, cleanup, hostSets, poolHostRule, registry);
        await rig.Pair.StartAsync();
        return rig;
    }

    private static PluginRegistry RegistryOf(PooledPluginFactory factory)
    {
        var registry = PooledFactories.EmptyRegistry(TimeProvider.System);
        registry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, "1.0.0");
        return registry;
    }

    public ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    public RigInstance NewInstance(params (string Key, string Value)[] config) => NewInstance(Guid.NewGuid(), config);

    public RigInstance NewBareInstance()
    {
        var assemblyPath = PoolFixtureAssemblies.PathOf("PluginForPool");
        var descriptor = new PluginTypeDescriber().Describe(assemblyPath, "pool-fixture-bare");
        var bare = PooledFactories.Of(descriptor, assemblyPath, Replicas, new PoolCalls(() => Replicas, TestPoolLaunches.Child()), Bindings, Time, PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, TimeSpan.FromSeconds(3), PooledTestBudgets.Defaults, Handles, 10_000, assignments: Assignments, verification: Verifications, offers: Offers);
        return NewInstance(bare, Guid.NewGuid());
    }

    public RigInstance NewInstance(PooledCallBudgets budgets, params (string Key, string Value)[] config)
    {
        var assemblyPath = PoolFixtureAssemblies.PathOf("PluginForPool");
        var factory = PooledFactories.Of(Descriptor, assemblyPath, Replicas, new PoolCalls(() => Replicas, TestPoolLaunches.Child()), Bindings, Time, PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, TimeSpan.FromSeconds(3), budgets, Handles, 10_000, assignments: Assignments, verification: Verifications, offers: Offers);
        return NewInstance(factory, Guid.NewGuid(), config);
    }

    public RigInstance NewInstance(Guid instanceId, params (string Key, string Value)[] config) => NewInstance(Factory, instanceId, config);

    private RigInstance NewInstance(PooledPluginFactory factory, Guid instanceId, params (string Key, string Value)[] config)
    {
        var fakes = PoolHostFakes.Create();
        config = PoolFixtureGates.WithStartGate(config, () => Path.Combine(Path.GetDirectoryName(NewProbe().Path)!, $"start-{instanceId:N}.gate"));
        if (config.Any(PoolFixtureGates.Hangs))
        {
            plugsHang = true;
            hungInstances.Add(instanceId);
        }

        gates.AddRange(PoolFixtureGates.PathsIn(config));
        var plugin = (PooledPlugin)factory.Create(instanceId, config.ToDictionary(pair => pair.Key, pair => pair.Value), fakes.Host);
        return new RigInstance(instanceId, fakes.Host, fakes.Logger, fakes.Events, fakes.Audit, fakes.Issues, fakes.Protector, plugin, Bindings, ReplicaId);
    }

    public Task<TResponse> FromPoolAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo) =>
        Pair.B.CallAsync(target, request, requestInfo, responseInfo, null, BindingMeta.For(Bindings, ReplicaId, request, requestInfo), CancellationToken.None);

    public Task FromPoolAsync<TRequest>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo) =>
        FromPoolAsync(target, request, requestInfo, PoolProtocolJson.Default.PoolEmpty);

    public async Task LoseReplica()
    {
        await lost.CancelAsync();
        await Pair.StopAAsync();
    }

    public async ValueTask DisposeAsync()
    {
        PoolFixtureGates.ReleaseAll(gates);
        var failures = new List<Exception>();
        var copiesEnded = true;
        foreach (var pool in new[] { main }.Concat(extras.Select(extra => extra.Wired)))
        {
            try
            {
                copiesEnded &= await pool.StopInstancesAsync(hungInstances, plugsHang);
            }
            catch (Exception failure)
            {
                copiesEnded = false;
                failures.Add(failure);
            }
        }

        Volatile.Write(ref copiesEndedBeforeTeardown, copiesEnded);
        await Handles.DisposeAsync();
        foreach (var pool in new[] { main }.Concat(extras.Select(extra => extra.Wired)))
        {
            await pool.DisposeAsync();
        }

        foreach (var extra in extras)
        {
            extra.Dispose();
        }

        lost.Dispose();
        if (Directory.Exists(mainFilesRoot))
        {
            Directory.Delete(mainFilesRoot, recursive: true);
        }

        foreach (var probe in probes)
        {
            probe.Dispose();
        }

        if (failures.Count > 0)
        {
            throw new AggregateException("The pooled rig could not stop every pool cleanly.", failures);
        }
    }

    internal sealed record RigInstance(
        Guid InstanceId,
        IPluginHostServices Host,
        RecordingLogger Logger,
        IDeviceEventSink Events,
        IPluginAuditSink Audit,
        IPluginIssueRegistry Issues,
        IPluginDataProtector Protector,
        PooledPlugin Plugin,
        PooledBindings Bindings,
        PoolReplicaId ReplicaId)
    {
        public PooledBinding? Binding => Bindings.FindInstance(InstanceId, ReplicaId);

        public void Bind(PoolReplicaId? replicaId = null) =>
            Bindings.Bind(new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", InstanceId, replicaId ?? ReplicaId, Host));
    }

    internal sealed class ExtraPool
    {
        private readonly CancellationTokenSource lost = new();

        private readonly string filesRoot = Path.Combine(Path.GetTempPath(), "pooled-rig-files-" + Guid.NewGuid().ToString("N"));

        internal ExtraPool(string poolId, PooledRig rig)
        {
            Pair = new SessionPair(null, rig.Time);
            var filesDirectory = PoolFileDirectory.Resolve(poolId, filesRoot);
            filesDirectory.Prepare();
            Wired = new WiredPool(Pair, new ObservedTimeProvider(), ReplicaId, rig.Time, rig.Bindings, rig.BackendLog, _ => { }, rig.HostRule, () => rig.Registry, filesDirectory);
            new PluginFilesHostEndpoints(rig.Offers, NullLogger<PluginFilesHostEndpoints>.Instance).Register(Pair.A, ReplicaId);
            Replica = new PoolReplica(poolId, ReplicaId, Environment.ProcessId, Wired.Calls, lost.Token);
            Wired.Calls.Prepare = (request, token) => rig.OfferedAsync(Replica, request, token);
        }

        public PoolReplicaId ReplicaId { get; } = PoolReplicaId.New();

        public string FilesRoot => filesRoot;

        public SessionPair Pair { get; }

        public RecordingPoolCaller Calls => Wired.Calls;

        public PoolReplica Replica { get; }

        internal WiredPool Wired { get; }

        internal Task LoseAsync() => lost.CancelAsync();

        internal void Dispose()
        {
            lost.Dispose();
            if (Directory.Exists(filesRoot))
            {
                Directory.Delete(filesRoot, recursive: true);
            }
        }
    }

    internal sealed class WiredPool
    {
        private readonly ObservedTimeProvider hostTime;
        private readonly GatedPoolCaller poolCaller;
        private readonly GatedPoolCaller backendCaller;
        private readonly PoolPluginFiles files;

        internal WiredPool(
            SessionPair pair,
            ObservedTimeProvider hostTime,
            PoolReplicaId replicaId,
            ObservedTimeProvider backendTime,
            PooledBindings bindings,
            RecordingLogger<HostEndpoints> backendLog,
            Action<FeedSubscribeRequest> onFeedSubscribe,
            IPoolHostRule poolHostRule,
            Func<PluginRegistry> registry,
            PoolFileDirectory filesDirectory)
        {
            Pair = pair;
            this.hostTime = hostTime;
            poolCaller = new GatedPoolCaller(pair.B, pair.TimeB);
            PoolCalls = new RecordingPoolCaller(poolCaller);
            files = new PoolPluginFiles(filesDirectory, PoolCalls, hostTime, NullLogger.Instance);
            Host = new PoolInstanceHost(PoolCalls, files, hostTime, NullLoggerFactory.Instance);
            Host.Register(pair.B);
            foreach (var endpoints in PoolEndpointSets.All)
            {
                endpoints.Register(pair.B, Host);
            }

            new BaselineHostEndpoints(new HostEndpoints(bindings, backendLog)).Register(pair.A, replicaId);
            new DeviceHostEndpoints(new HostEndpoints(bindings, backendLog)).Register(pair.A, replicaId);
            new DataHostEndpoints(new HostEndpoints(bindings, backendLog), bindings).Register(pair.A, replicaId);
            new WorkloadHostEndpoints(new HostEndpoints(bindings, backendLog), poolHostRule).Register(pair.A, replicaId);
            new PeerHostEndpoints(new HostEndpoints(bindings, backendLog)).Register(pair.A, replicaId);
            pair.A.Handle(FeedTargets.Subscribe, PoolFeedJson.Default.FeedSubscribeRequest, PoolProtocolJson.Default.PoolEmpty, (request, _, _) =>
            {
                onFeedSubscribe(request);
                return Task.FromResult(new PoolEmpty());
            });
            backendCaller = new GatedPoolCaller(pair.A, backendTime);
            Calls = new RecordingPoolCaller(backendCaller);
        }

        public SessionPair Pair { get; }

        public PoolInstanceHost Host { get; }

        public RecordingPoolCaller PoolCalls { get; }

        public RecordingPoolCaller Calls { get; }

        internal async Task<bool> StopInstancesAsync(HashSet<Guid> hungInstances, bool plugsHang)
        {
            var timers = hostTime.CreatedCount(PoolInstanceHost.ShutdownBudget);
            var ending = Host.InstanceIds.Where(id => !hungInstances.Contains(id)).Select(Host.WhenCopyEnded).ToList();
            var stopping = Host.StopAllAsync(new TeardownClock(PoolInstanceHost.ShutdownBudget, hostTime));
            using var guard = new CancellationTokenSource();
            var expired = Task.Delay(HangGuard, guard.Token);
            while (!stopping.IsCompleted)
            {
                var timerCreated = plugsHang ? hostTime.WaitForTimerAsync(PoolInstanceHost.ShutdownBudget, timers + 1) : new TaskCompletionSource().Task;
                var finished = await Task.WhenAny(stopping, timerCreated, expired);
                if (finished == expired)
                {
                    throw new TimeoutException($"The pooled rig waited {HangGuard.TotalSeconds:0} s for the pool instance host to stop every instance and it had not.");
                }

                if (finished == timerCreated)
                {
                    timers++;
                    hostTime.Advance(TimeSpan.FromMinutes(1));
                }
            }

            await guard.CancelAsync();
            await stopping;
            await Task.WhenAll(ending).GuardedAsync("every pool instance copy to end");
            return ending.All(copy => copy.IsCompleted);
        }

        internal async Task DisposeAsync()
        {
            await files.DisposeAsync();
            poolCaller.Dispose();
            backendCaller.Dispose();
            await Pair.DisposeAsync();
        }
    }

    private sealed class FixedReplicas(PoolReplica replica) : IPoolReplicas, IPoolPublications
    {
        private readonly ConcurrentDictionary<string, PoolReplica> others = new(StringComparer.Ordinal);

        private readonly Lock observersGate = new();
        private readonly List<Action<PoolReplica>> observers = [];
        private readonly Dictionary<string, TaskCompletionSource<PoolReplica>> waiting = [];

        public void Add(PoolReplica other)
        {
            Action<PoolReplica>[] seeing;
            TaskCompletionSource<PoolReplica>? waiters;
            lock (observersGate)
            {
                others[other.PoolId] = other;
                seeing = [.. observers];
                waiters = waiting.GetValueOrDefault(other.PoolId);
                waiting.Remove(other.PoolId);
            }

            waiters?.TrySetResult(other);

            foreach (var observer in seeing)
            {
                observer(other);
            }
        }

        private PoolReplica? Of(string poolId) =>
            poolId == replica.PoolId ? replica : others.GetValueOrDefault(poolId) is { Lost.IsCancellationRequested: false } found ? found : null;

        public IReadOnlyList<PoolReplica> Published => [replica, .. others.Values.Where(other => !other.Lost.IsCancellationRequested)];

        public IDisposable Observe(Action<PoolReplica> published)
        {
            IReadOnlyList<PoolReplica> now;
            lock (observersGate)
            {
                observers.Add(published);
                now = Published;
            }

            foreach (var each in now)
            {
                published(each);
            }

            return new NoObservation();
        }

        public List<(PoolReplicaId ReplicaId, string Reason)> Abandoned { get; } = [];

        public void Abandon(PoolReplicaId replicaId, string reason)
        {
            lock (Abandoned)
            {
                Abandoned.Add((replicaId, reason));
            }
        }

        public PoolReplica? TryGetLocal(string poolId) => Of(poolId);

        public PoolReplica? Find(PoolReplicaId replicaId)
        {
            lock (Abandoned)
            {
                if (Abandoned.Any(entry => entry.ReplicaId == replicaId))
                {
                    return null;
                }
            }

            return Published.FirstOrDefault(each => each.ReplicaId == replicaId && !each.Lost.IsCancellationRequested);
        }

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
        {
            lock (observersGate)
            {
                if (Of(poolId) is { } found)
                {
                    return Task.FromResult(found);
                }

                if (!waiting.TryGetValue(poolId, out var waiter))
                {
                    waiting[poolId] = waiter = new TaskCompletionSource<PoolReplica>(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                return waiter.Task.WaitAsync(cancellationToken);
            }
        }
    }
}
