using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledBlockForwardingPlacementTests
{
    private const string BlocksOnlyType = "blocks-only";

    private const string Pool = "garage";

    [Fact]
    public void A_blocks_only_type_placed_in_a_single_copy_pool_another_backend_hosts_gets_a_forward_destination()
    {
        var forwarding = ForwardingOf(clustered: true, placedIn: Pool);

        forwarding.DestinationOf(BlocksOnlyType).Should().Be(
            new PoolTypeForwardDestination(BlockForwardingDoubles.Host, Pool, BlockForwardingDoubles.PoolReplica, BlocksOnlyType));
    }

    [Fact]
    public void An_unplaced_blocks_only_type_has_no_forward_destination()
    {
        ForwardingOf(clustered: true, placedIn: null).DestinationOf(BlocksOnlyType).Should().BeNull();
    }

    [Fact]
    public void A_blocks_only_type_on_a_single_backend_has_no_forward_destination()
    {
        ForwardingOf(clustered: false, placedIn: Pool).DestinationOf(BlocksOnlyType).Should().BeNull();
    }

    private static PooledBlockForwarding ForwardingOf(bool clustered, string? placedIn)
    {
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(clustered);
        var assignments = new FixedPoolAssignments();
        if (placedIn is not null)
        {
            assignments.Assign(BlocksOnlyType, placedIn);
        }

        var rule = new PoolHostRule(coordination, TestPoolLaunches.Child(), new ControllableReplicas(), assignments);
        return BlockForwardingDoubles.Over(rule, BlockForwardingDoubles.HostedBy(Pool), new RecordingPoolTypeForward());
    }
}
