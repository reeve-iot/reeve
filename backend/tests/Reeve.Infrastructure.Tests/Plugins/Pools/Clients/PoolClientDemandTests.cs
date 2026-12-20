using AwesomeAssertions;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientDemandTests
{
    private static readonly Dictionary<string, string> Hashes = new() { ["garage"] = "0123456789abcdef0123456789abcdef" };

    [Fact]
    public void A_serving_replica_outside_safe_mode_wants_a_client_per_pool_built_with_the_fingerprint_of_the_token_hash()
    {
        var demand = PoolClientDemand.Of(ReplicaPhase.Serving, false, Hashes);

        demand.Should().Equal(new Dictionary<string, string> { ["garage"] = PoolTokenFingerprint.OfHash(Hashes["garage"]) });
    }

    [Theory]
    [InlineData(ReplicaPhase.Starting)]
    [InlineData(ReplicaPhase.Loading)]
    [InlineData(ReplicaPhase.CatchingUp)]
    [InlineData(ReplicaPhase.Activated)]
    [InlineData(ReplicaPhase.Fencing)]
    [InlineData(ReplicaPhase.Fenced)]
    [InlineData(ReplicaPhase.Draining)]
    [InlineData(ReplicaPhase.Exited)]
    public void A_replica_that_does_not_serve_wants_no_client(ReplicaPhase phase)
    {
        PoolClientDemand.Of(phase, false, Hashes).Should().BeEmpty();
    }

    [Fact]
    public void A_replica_in_safe_mode_wants_no_client_however_it_serves()
    {
        PoolClientDemand.Of(ReplicaPhase.Serving, true, Hashes).Should().BeEmpty();
    }
}
