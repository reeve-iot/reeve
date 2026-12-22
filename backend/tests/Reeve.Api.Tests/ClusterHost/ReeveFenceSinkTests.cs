using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.ClusterHost;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Api.Tests.ClusterHost;

public sealed class ReeveFenceSinkTests
{
    [Fact]
    public async Task A_fence_makes_the_replica_ineligible()
    {
        var eligibility = new ReplicaEligibility();
        var sink = new ReeveFenceSink(eligibility, NullLogger<ReeveFenceSink>.Instance);

        await sink.AbortConnectionsAsync(CancellationToken.None);

        eligibility.IsEligible.Should().BeFalse();
        eligibility.Fences.Should().Be(1);
    }

    [Fact]
    public async Task Every_fence_is_counted_even_while_the_replica_is_already_ineligible()
    {
        var eligibility = new ReplicaEligibility();
        var sink = new ReeveFenceSink(eligibility, NullLogger<ReeveFenceSink>.Instance);
        await sink.AbortConnectionsAsync(CancellationToken.None);
        var seen = eligibility.Fences;

        await sink.AbortConnectionsAsync(CancellationToken.None);

        eligibility.TryReadmit(seen).Should().BeFalse("a Serving read counted before the second fence must not readmit");
    }
}
