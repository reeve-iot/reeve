using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.Tests.Shared;
using NSubstitute;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class PooledRig : IAsyncDisposable
{
    public const string FixtureTypeId = "pool-fixture";

    private readonly CancellationTokenSource lost = new();
    private readonly GatedPoolCaller backendCaller;
    private readonly GatedPoolCaller poolCaller;
    private readonly List<ProbeFile> probes = [];
    private bool plugsHang;

    private PooledRig(PoolSessionOptions? sessionOptions)
    {
        Pair = new SessionPair(sessionOptions, Time);
        poolCaller = new GatedPoolCaller(Pair.B, Pair.TimeB);
        Host = new PoolInstanceHost(poolCaller, HostTime, NullLoggerFactory.Instance);
        Host.Register(Pair.B);
        new BaselineHostEndpoints(Instances).Register(Pair.A, ReplicaId);
        backendCaller = new GatedPoolCaller(Pair.A, Time);
        Calls = new RecordingPoolCaller(backendCaller);
        Replicas = new FixedReplicas(new PoolReplica(PoolIds.Default, ReplicaId, Environment.ProcessId, Calls, lost.Token));
        var assemblyPath = PoolFixtureAssemblies.PathOf("PluginForPool");
        Descriptor = new PluginTypeDescriber().Describe(new DescribeTypeRequest(assemblyPath, FixtureTypeId));
        Factory = new PooledPluginFactory(Descriptor, assemblyPath, Replicas, Instances, Time);
    }

    public ObservedTimeProvider Time { get; } = new();

    public ObservedTimeProvider HostTime { get; } = new();

    public PooledInstances Instances { get; } = new();

    public PoolReplicaId ReplicaId { get; } = PoolReplicaId.New();

    public SessionPair Pair { get; }

    public PoolInstanceHost Host { get; }

    public RecordingPoolCaller Calls { get; }

    public IPoolReplicas Replicas { get; }

    public PluginTypeDescriptor Descriptor { get; }

    public PooledPluginFactory Factory { get; }

    public static async Task<PooledRig> StartAsync(PoolSessionOptions? sessionOptions = null)
    {
        var rig = new PooledRig(sessionOptions);
        await rig.Pair.StartAsync();
        return rig;
    }

    public ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    public RigInstance NewInstance(params (string Key, string Value)[] config) => NewInstance(Guid.NewGuid(), config);

    public RigInstance NewInstance(Guid instanceId, params (string Key, string Value)[] config)
    {
        var fakes = PoolHostFakes.Create();
        plugsHang |= config.Any(pair => pair.Key is "start" or "stop" && pair.Value == "hang");
        var plugin = (PooledPlugin)Factory.Create(instanceId, config.ToDictionary(pair => pair.Key, pair => pair.Value), fakes.Host);
        return new RigInstance(instanceId, fakes.Host, fakes.Logger, fakes.Events, fakes.Audit, fakes.Issues, fakes.Protector, plugin, Instances, ReplicaId);
    }

    public Task<TResponse> FromPoolAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo) =>
        Pair.B.CallAsync(target, request, requestInfo, responseInfo, null, null, CancellationToken.None);

    public Task FromPoolAsync<TRequest>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo) =>
        FromPoolAsync(target, request, requestInfo, PoolProtocolJson.Default.PoolEmpty);

    public async Task LoseReplica()
    {
        await lost.CancelAsync();
        await Pair.StopAAsync();
    }

    public async ValueTask DisposeAsync()
    {
        var timers = HostTime.CreatedCount(PoolInstanceHost.ShutdownBudget);
        var stopping = Host.StopAllAsync(CancellationToken.None);
        while (plugsHang && !stopping.IsCompleted)
        {
            timers++;
            await Task.WhenAny(stopping, HostTime.WaitForTimerAsync(PoolInstanceHost.ShutdownBudget, timers));
            if (!stopping.IsCompleted)
            {
                HostTime.Advance(TimeSpan.FromMinutes(1));
            }
        }

        await stopping;
        poolCaller.Dispose();
        backendCaller.Dispose();
        await Pair.DisposeAsync();
        lost.Dispose();
        foreach (var probe in probes)
        {
            probe.Dispose();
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
        PooledInstances Instances,
        PoolReplicaId ReplicaId)
    {
        public PooledBinding? Binding => Instances.Find(InstanceId, ReplicaId);

        public void Bind(PoolReplicaId? replicaId = null) =>
            Instances.Bind(new PooledBinding(InstanceId, replicaId ?? ReplicaId, Host));
    }

    private sealed class FixedReplicas(PoolReplica replica) : IPoolReplicas
    {
        public PoolReplica? TryGetLocal(string poolId) => replica;

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) => Task.FromResult(replica);
    }
}
