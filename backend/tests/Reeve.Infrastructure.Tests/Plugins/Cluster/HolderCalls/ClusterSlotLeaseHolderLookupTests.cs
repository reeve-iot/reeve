using AwesomeAssertions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls;

public sealed class ClusterSlotLeaseHolderLookupTests
{
    private const string LeaseKey = "plugin-conn:p.type:0123:hub";

    private readonly IClusterSlots _slots = Substitute.For<IClusterSlots>();

    private static SlotHolder Holder(string replicaId) => new() { Id = Guid.NewGuid().ToString("N"), ReplicaId = replicaId, Epoch = 1 };

    private Task<string?> FindAsync(params SlotHolder[] holders)
    {
        _slots.ReadHoldersAsync(LeaseKey, Arg.Any<CancellationToken>()).Returns(holders);
        return new ClusterSlotLeaseHolderLookup(new Lazy<IClusterSlots>(_slots)).FindHolderReplicaAsync(LeaseKey, CancellationToken.None);
    }

    [Fact]
    public async Task The_one_valid_holder_of_the_lease_names_the_replica_to_forward_to()
    {
        (await FindAsync(Holder("replica-b"))).Should().Be("replica-b");
    }

    [Fact]
    public async Task A_lease_with_no_valid_holder_has_none()
    {
        (await FindAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_lease_read_with_more_than_one_holder_has_no_single_holder_to_forward_to()
    {
        (await FindAsync(Holder("replica-b"), Holder("replica-c"))).Should().BeNull();
    }
}
