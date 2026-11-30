using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.ClusterHost;
using Reeve.Cluster.AspNetCore;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Api.Tests.ClusterHost;

public sealed class ReeveFenceSinkTests
{
    [Fact]
    public async Task Fence_step_4_aborts_the_open_connections_and_makes_the_replica_ineligible()
    {
        var connections = new ClusterConnections();
        var eligibility = new ReplicaEligibility();
        var aborted = new CancellationTokenSource();
        var context = new DefaultHttpContext();
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature>(new Lifetime(aborted));
        using var tracked = connections.Track(context);
        var sink = new ReeveFenceSink(connections, eligibility, NullLogger<ReeveFenceSink>.Instance);

        await sink.AbortConnectionsAsync(CancellationToken.None);

        aborted.IsCancellationRequested.Should().BeTrue("the tracked connection is aborted");
        connections.Count.Should().Be(0);
        eligibility.IsEligible.Should().BeFalse();
        eligibility.Fences.Should().Be(1);
    }

    [Fact]
    public async Task Every_fence_is_counted_even_while_the_replica_is_already_ineligible()
    {
        var eligibility = new ReplicaEligibility();
        var sink = new ReeveFenceSink(new ClusterConnections(), eligibility, NullLogger<ReeveFenceSink>.Instance);
        await sink.AbortConnectionsAsync(CancellationToken.None);
        var seen = eligibility.Fences;

        await sink.AbortConnectionsAsync(CancellationToken.None);

        eligibility.TryReadmit(seen).Should().BeFalse("a Serving read counted before the second fence must not readmit");
    }

    private sealed class Lifetime(CancellationTokenSource aborted) : Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get => aborted.Token; set { } }

        public void Abort() => aborted.Cancel();
    }
}
