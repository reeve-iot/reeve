using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class ClusterRunningReplicasTests
{
    private readonly IClusterStatus status = Substitute.For<IClusterStatus>();
    private readonly FakeTimeProvider time = new();

    private ClusterRunningReplicas Reader() => new(status, time);

    [Fact]
    public async Task Lists_the_running_members_and_leaves_out_the_stopped_and_the_crashed()
    {
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(ReplicaRunningTests.Roster(
            ReplicaRunningTests.Member("a", "active", true),
            ReplicaRunningTests.Member("fenced", "fenced", false),
            ReplicaRunningTests.Member("stopped", "draining", true),
            ReplicaRunningTests.Member("crashed", "active", false)));

        var running = await Reader().ReadAsync(CancellationToken.None);

        running.Should().BeEquivalentTo(["a", "fenced"]);
    }

    [Fact]
    public async Task A_fenced_row_whose_lease_ended_long_ago_is_still_running()
    {
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(ReplicaRunningTests.Roster(
            ReplicaRunningTests.Member("a", "active", true),
            ReplicaRunningTests.Member("ghost", "fenced", false) with { LeaseExpiresAt = DateTimeOffset.UnixEpoch.AddDays(-3) }));

        var running = await Reader().ReadAsync(CancellationToken.None);

        running.Should().BeEquivalentTo(["a", "ghost"]);
    }

    [Fact]
    public async Task A_read_that_outlasts_the_bound_throws_a_timeout_not_an_empty_roster()
    {
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return ReplicaRunningTests.Roster();
        });

        var read = Reader().ReadAsync(CancellationToken.None);
        time.Advance(ClusterRunningReplicas.Bound);

        await read.Invoking(r => r).Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task A_cancelled_caller_gets_the_cancellation_not_a_timeout()
    {
        using var cts = new CancellationTokenSource();
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns<ClusterStatusRead>(call =>
        {
            call.Arg<CancellationToken>().ThrowIfCancellationRequested();
            return ReplicaRunningTests.Roster();
        });
        await cts.CancelAsync();

        var act = () => Reader().ReadAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_fault_of_the_status_read_propagates()
    {
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns<ClusterStatusRead>(_ => throw new InvalidOperationException("database unavailable"));

        var act = () => Reader().ReadAsync(CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
