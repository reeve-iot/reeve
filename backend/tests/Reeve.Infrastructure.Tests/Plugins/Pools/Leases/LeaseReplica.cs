using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal sealed class LeaseReplica : IAsyncDisposable
{
    private readonly LeaseCluster cluster;
    private readonly LateReplicas late = new();
    private readonly ConcurrentDictionary<Guid, PooledPlugin> running = new();
    private readonly ConcurrentQueue<(string Target, string Kind)> relayed = new();
    private readonly List<ProbeFile> probes = [];
    private readonly PoolLossRecovery recovery;
    private readonly ILoggerFactory loggerFactory;
    private readonly PooledPluginFactory factory;
    private int lookups;

    public LeaseReplica(LeaseCluster cluster, string name)
    {
        this.cluster = cluster;
        Name = name;
        Phase = new FakePhase(ReplicaPhase.Serving);
        Mutexes = new ClusterMutexProvider(
            cluster.Observed, Phase, cluster.Time, Options.Create(new ClusterOptions()), Options.Create(MutexOptions), NullLogger<ClusterMutex>.Instance);
        Relay = Substitute.For<IReplicaRequestRelay>();
        Relay.Local.Returns(new ReplicaProcess(name, Guid.NewGuid()));
        Relay.SendToReplicaAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                relayed.Enqueue((call.ArgAt<string>(0), call.ArgAt<string>(1)));
                var answer = await cluster.Find(call.ArgAt<string>(0)).HolderCalls.HandleAsync(call.ArgAt<string>(2), call.ArgAt<CancellationToken>(5));
                return (ReplicaRelayOutcome)new ReplicaRelayOutcome.Answered(answer);
            });
        Manager = Substitute.For<IPluginInstanceManager>();
        Manager.GetInputPlugin(Arg.Any<Guid>()).Returns(call => InputOf(call.Arg<Guid>()));
        Manager.GetPluginTypeId(Arg.Any<Guid>()).Returns(LeaseCluster.PluginTypeId);
        Manager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<CallResult>(new CallResult.Ok(null)));
        HolderCalls = new PluginHolderCalls(
            Leases,
            new TableLookup(this),
            Relay,
            new PluginHolderCallBudget(
                Options.Create(new WorkloadGatewayOptions { CommandTimeoutSeconds = 30 }),
                Options.Create(new ClusterOptions { ActionTimeBudget = TimeSpan.FromSeconds(55) })),
            new Lazy<IPluginInstanceManager>(Manager),
            NullLogger<PluginHolderCalls>.Instance);
        Lifetime = new FakeHostLifetime();
        LeaseLogger = new RecordingLogger<PooledLeases>();
        PooledLeases = new PooledLeases(new PoolCalls(() => late), Options.Create(MutexOptions), cluster.Time, LeaseLogger, Lifetime);
        Instances = new PooledInstances([PooledLeases], NullLogger<PooledInstances>.Instance);
        var endpoints = new HostEndpoints(Instances, NullLogger<HostEndpoints>.Instance);
        loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        Supervisor = new DefaultPoolSupervisor(
            Launcher,
            Options.Create(new PluginPoolsOptions
            {
                Default = new DefaultPoolOptions
                {
                    HostPath = Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"),
                    RestartDelay = RestartDelay,
                    HeartbeatSeconds = 30,
                },
            }),
            cluster.Time,
            loggerFactory,
            [new BaselineHostEndpoints(endpoints), new LeaseHostEndpoints(endpoints, PooledLeases), new HolderHostEndpoints(endpoints)],
            new TestHostApplicationLifetime());
        late.Inner = Supervisor;
        recovery = new PoolLossRecovery(Supervisor, Instances, Manager, NullLogger<PoolLossRecovery>.Instance);
        var assemblyPath = PoolFixtureAssemblies.PathOf("PoolLeasePlugin");
        var descriptor = new PluginTypeDescriber().Describe(new DescribeTypeRequest(assemblyPath, LeaseCluster.PluginTypeId));
        factory = new PooledPluginFactory(descriptor, assemblyPath, late, new PoolCalls(() => late), Instances, cluster.Time, PooledEgressParts.WithoutGates);
    }

    public static TimeSpan RestartDelay { get; } = TimeSpan.FromMilliseconds(100);

    public string Name { get; }

    public ClusterMutexOptions MutexOptions { get; } = new();

    public FakePhase Phase { get; }

    public ClusterMutexProvider Mutexes { get; }

    public PluginConnectionLeases Leases { get; } = new();

    public IReplicaRequestRelay Relay { get; }

    public IPluginInstanceManager Manager { get; }

    public PluginHolderCalls HolderCalls { get; }

    public FakeHostLifetime Lifetime { get; }

    public RecordingLogger<PooledLeases> LeaseLogger { get; }

    public PooledLeases PooledLeases { get; }

    public PooledInstances Instances { get; }

    public CapturingPoolLauncher Launcher { get; } = new();

    public RecordingLoggerProvider Logs { get; } = new();

    public DefaultPoolSupervisor Supervisor { get; }

    public int Lookups => Volatile.Read(ref lookups);

    public IReadOnlyList<(string Target, string Kind)> Relayed => [.. relayed];

    public ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    public async Task StartAsync()
    {
        await Supervisor.StartAsync(CancellationToken.None).GuardedAsync($"the supervisor of {Name} to start");
        await recovery.StartAsync(CancellationToken.None).GuardedAsync($"the loss recovery of {Name} to start");
    }

    public Task<PoolReplica> ReplicaAsync() =>
        Supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).GuardedAsync($"a pool replica to be published on {Name}");

    public async Task<LeaseInstance> StartInstanceAsync(Guid instanceId, ProbeFile probe, string resource = LeaseCluster.Resource, string? holdRelease = null)
    {
        var fakes = PoolHostFakes.Create();
        var ownership = new PluginConnectionOwnership(Mutexes, HolderCalls, LeaseCluster.PluginTypeId, instanceId);
        fakes.Host.Has<IPluginConnectionOwnership>().Returns(true);
        fakes.Host.TryGet<IPluginConnectionOwnership>().Returns(ownership);
        var retryGate = Path.Combine(Path.GetDirectoryName(probe.Path)!, $"retry-{instanceId:N}-{Guid.NewGuid():N}.gate");
        var config = new Dictionary<string, string> { ["resource"] = resource, ["probe"] = probe.Path, ["retry-gate"] = retryGate };
        if (holdRelease is not null)
        {
            config["hold-release"] = holdRelease;
        }

        var plugin = (PooledPlugin)factory.Create(instanceId, config, fakes.Host);
        running[instanceId] = plugin;
        await plugin.StartAsync(CancellationToken.None).GuardedAsync($"instance {instanceId:N} to start on {Name}");
        return new LeaseInstance(instanceId, plugin, ownership, probe, PluginHolderCalls.LeaseKey(LeaseCluster.PluginTypeId, instanceId, resource), resource, retryGate);
    }

    public async Task StopInstanceAsync(LeaseInstance instance)
    {
        running.TryRemove(instance.InstanceId, out _);
        await instance.Plugin.StopAsync(CancellationToken.None).GuardedAsync($"instance {instance.InstanceId:N} to stop on {Name}");
        await instance.Plugin.DisposeAsync().AsTask().GuardedAsync($"instance {instance.InstanceId:N} to be disposed on {Name}");
    }

    public PooledBinding BindingOf(LeaseInstance instance, PoolReplica replica)
    {
        var binding = Instances.Find(instance.InstanceId, replica.ReplicaId);
        binding.Should().NotBeNull("the instance is bound to the replica that runs it");
        return binding!;
    }

    public ValueTask DisposeAsync() => LeaseCleanup.RunAllAsync(
        StopPluginsAsync,
        () => new ValueTask(recovery.StopAsync(CancellationToken.None).WaitAsync(LeaseCluster.Guard)),
        StopSupervisorAsync,
        () => new ValueTask(Launcher.KillAllAndWaitAsync()),
        () => Run(recovery.Dispose),
        () => Run(Supervisor.Dispose),
        () => Run(loggerFactory.Dispose),
        () => Run(Lifetime.Dispose),
        () => Run(() =>
        {
            foreach (var probe in probes)
            {
                probe.Dispose();
            }
        }));

    private static ValueTask Run(Action action)
    {
        action();
        return ValueTask.CompletedTask;
    }

    private async ValueTask StopPluginsAsync()
    {
        foreach (var plugin in running.Values)
        {
            try
            {
                await plugin.StopAsync(CancellationToken.None).WaitAsync(LeaseCluster.Guard);
                await plugin.DisposeAsync().AsTask().WaitAsync(LeaseCluster.Guard);
            }
            catch (Exception exception) when (exception is not TimeoutException)
            {
            }
        }
    }

    private async ValueTask StopSupervisorAsync()
    {
        var stopping = Supervisor.StopAsync(CancellationToken.None);
        if (await Task.WhenAny(stopping, Task.Delay(LeaseCluster.Guard)) != stopping)
        {
            Launcher.KillAll();
        }

        await stopping.WaitAsync(LeaseCluster.Guard);
    }

    private IInputPlugin? InputOf(Guid instanceId) =>
        running.TryGetValue(instanceId, out var plugin) ? plugin.TryGetCapability<IInputPlugin>() : null;

    private sealed class TableLookup(LeaseReplica owner) : IPluginLeaseHolderLookup
    {
        public async Task<string?> FindHolderReplicaAsync(string leaseKey, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref owner.lookups);
            foreach (var replica in owner.cluster.Replicas)
            {
                if (await replica.Leases.HoldsAsync(leaseKey, cancellationToken))
                {
                    return replica.Name;
                }
            }

            return null;
        }
    }

    private sealed class LateReplicas : IPoolReplicas
    {
        public IPoolReplicas Inner { get; set; } = null!;

        public PoolReplica? TryGetLocal(string poolId) => Inner.TryGetLocal(poolId);

        public PoolReplica? Find(PoolReplicaId replicaId) => Inner.Find(replicaId);

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) => Inner.WaitForLocalAsync(poolId, cancellationToken);

        public void Abandon(PoolReplicaId replicaId, string reason) => Inner.Abandon(replicaId, reason);
    }
}

internal sealed record LeaseInstance(Guid InstanceId, PooledPlugin Plugin, IPluginConnectionOwnership Ownership, ProbeFile Probe, string LeaseKey, string Resource, string RetryGate)
{
    private long retriesAllowed;

    public void AllowRetry()
    {
        var pending = RetryGate + ".next";
        File.WriteAllText(pending, Interlocked.Increment(ref retriesAllowed).ToString());
        File.Move(pending, RetryGate, overwrite: true);
    }

    public IInputPlugin Input => Plugin.TryGetCapability<IInputPlugin>()!;
}
