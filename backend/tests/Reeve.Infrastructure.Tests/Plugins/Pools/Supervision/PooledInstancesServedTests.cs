using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PooledInstancesServedTests
{
    private const string Type = "fixture.plugin";
    private readonly FixedPluginConfig config = new();
    private readonly List<string> connected = [];

    private IPooledInstances Pooled()
    {
        var roster = Substitute.For<IPoolClientRoster>();
        roster.Connected().Returns(_ => connected.Select(poolId => new ConnectedPool(poolId, Substitute.For<IClusterClient>())).ToList());
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));
        var proxies = new PooledProxies(registry, () => throw new InvalidOperationException(), config, TimeProvider.System);
        return new PooledInstances(config, registry, proxies, new PoolEnsureSignal(), Substitute.For<IPoolApplies>(), Substitute.For<IPoolOperations>(), () => roster, TimeProvider.System, NullLogger<PooledInstances>.Instance);
    }

    private void Assigned(string? poolId) => config.Assign(poolId is null ? [] : [(Type, poolId)]);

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
    public void A_replica_before_its_first_configuration_serves_nothing()
    {
        config.Value = null;
        connected.Add("pool-a");

        Pooled().ServesLiveType(Type).Should().BeFalse();
    }
}
