using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolInstanceActivityTests
{
    private readonly Guid instance = Guid.NewGuid();
    private readonly PooledProxies proxies = new(
        new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])),
        () => throw new InvalidOperationException(), Substitute.For<Reeve.Cluster.IClusterGenerations>(), TimeProvider.System);
    private readonly IReplicaRosterReader roster = Substitute.For<IReplicaRosterReader>();
    private readonly IOwnershipCoordinationMode coordination = Substitute.For<IOwnershipCoordinationMode>();

    private IPoolInstanceActivity Activity() => new PoolInstanceActivity(proxies, () => roster, coordination);

    [Fact]
    public async Task An_instance_this_replica_never_saw_in_its_pool_may_not_run_on_a_single_node()
    {
        coordination.IsClustered.Returns(false);

        (await Activity().MayRunAsync(instance, CancellationToken.None)).Should().BeFalse();
    }

    [Theory]
    [InlineData("starting", true)]
    [InlineData("failed", true)]
    [InlineData("stopped", false)]
    public async Task An_instance_the_pool_lists_may_run_unless_the_pool_lists_it_stopped(string state, bool expected)
    {
        coordination.IsClustered.Returns(false);
        InstanceState observed = state switch
        {
            "starting" => new InstanceState.Starting(),
            "failed" => new InstanceState.Failed(new Fault("x", "broke", new Dictionary<string, string>())),
            _ => new InstanceState.Stopped(),
        };
        proxies.Apply("pool-a", new PoolObserved(1, "b", [new ObservedInstance(instance, 0, observed, [])]));

        (await Activity().MayRunAsync(instance, CancellationToken.None)).Should().Be(expected);
    }
}
