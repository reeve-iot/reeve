using System.Collections.Frozen;
using AwesomeAssertions;
using NSubstitute;
using Orleans;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PooledInstancesServedTests
{
    private const string Type = "fixture.plugin";
    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly List<string> connected = [];

    private IPooledInstances Pooled()
    {
        var roster = Substitute.For<IPoolClientRoster>();
        roster.Connected().Returns(_ => connected.Select(poolId => new ConnectedPool(poolId, Substitute.For<IClusterClient>())).ToList());
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));
        var proxies = new PooledProxies(registry, () => throw new InvalidOperationException(), generations, TimeProvider.System);
        return new PooledInstances(generations, registry, proxies, new PoolEnsureSignal(), new PoolBackoffResets(), Substitute.For<IPoolOperations>(), () => roster, TimeProvider.System);
    }

    private void Assigned(string? poolId)
    {
        var generation = Substitute.For<IGeneration>();
        generation.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType)
            .Returns(new PluginPoolAssignmentState((poolId is null ? [] : new Dictionary<string, string> { [Type] = poolId }).ToFrozenDictionary()));
        generations.Current.Returns(generation);
    }

    [Fact]
    public void A_type_is_served_live_only_when_it_is_assigned_to_a_pool_this_replica_has_a_connected_client_for()
    {
        Assigned("pool-a");
        Pooled().ServesLiveType(Type).Should().BeFalse();

        connected.Add("pool-b");
        Pooled().ServesLiveType(Type).Should().BeFalse();

        connected.Add("pool-a");
        Pooled().ServesLiveType(Type).Should().BeTrue();

        Assigned(null);
        Pooled().ServesLiveType(Type).Should().BeFalse();
    }

    [Fact]
    public void A_replica_before_its_first_generation_serves_nothing()
    {
        generations.Current.Returns((IGeneration?)null);
        connected.Add("pool-a");

        Pooled().ServesLiveType(Type).Should().BeFalse();
    }
}
