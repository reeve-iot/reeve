using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

internal sealed class RemotePluginRig
{
    public const string TypeId = "pool-fixture";

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    public RemotePluginRig(params string[] contracts)
    {
        Contracts = contracts.Length == 0 ? [InstanceContracts.Input] : contracts;
        Assignments.Assign(TypeId, PoolForwardRig.PoolId);
        var replicas = Substitute.For<IPoolReplicas>();
        Registry = PooledFactories.EmptyRegistry(Time);
        Factory = PooledFactories.FactoriesOver(
                replicas, new PoolCalls(() => replicas, TestPoolLaunches.Child()), new PooledBindings(), Time, assignments: Assignments)
            .Create(TypeId, "1.0.0", "/plugins/pool-fixture/pool-fixture.dll", PooledFactories.MinimalDeclaration);
        Registry.TryRegister(Factory, PluginFactoryOrigin.HotNativeInstall, "1.0.0");
        Entry = EntryOf(Forward, Contracts);
    }

    public PoolForwardRig Forward { get; } = new();

    public FakeTimeProvider Time { get; } = new(RemoteRoster.Now);

    public FixedPoolAssignments Assignments { get; } = new();

    public string[] Contracts { get; }

    public PluginRegistry Registry { get; }

    public PooledPluginFactory Factory { get; }

    public RemoteEntry Entry { get; }

    public List<RemoteKey> Forgotten { get; } = [];

    private PoolCallbackSessions? sessions;

    public PoolCallbackSessions Sessions => sessions ??= new PoolCallbackSessions(
        Forward.SenderRelay, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Time, NullLogger<PoolCallbackSessions>.Instance);

    public PooledRemotePlugin Plugin => Factory.CreateRemote(Entry, Forward.Sender, Forgotten.Add, Interval, Sessions);

    public static RemoteEntry EntryOf(PoolForwardRig forward, string[] contracts, string? discovery = null, string? version = null, bool httpEndpoints = false) =>
        new(
            forward.InstanceId,
            TypeId,
            PoolForwardRig.PoolId,
            forward.ReplicaId.Value,
            forward.HostRelay.Local,
            PoolForwardRig.Incarnation,
            contracts.ToHashSet(StringComparer.Ordinal),
            discovery,
            null,
            null,
            version,
            httpEndpoints);
}
