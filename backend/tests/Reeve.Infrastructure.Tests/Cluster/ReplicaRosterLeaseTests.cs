using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class ReplicaRosterLeaseTests
{
    private static ClusterMemberStatus Member(string id, string state, bool leaseValid) => new()
    {
        ReplicaId = id, Epoch = 1, State = state, LeaseExpiresAt = DateTimeOffset.UnixEpoch, LeaseValid = leaseValid, AppliedSeq = 0,
        ServingSince = null, Version = "8.13.0", Protocol = 1, Sections = [], Fences = [],
    };

    private static async Task<ReplicaRoster> ReadAsync(params ClusterMemberStatus[] members)
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        bootState.ReadAllAsync(Arg.Any<CancellationToken>()).Returns([]);
        var status = Substitute.For<IClusterStatus>();
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(new ClusterStatusRead { ReadAt = DateTimeOffset.UnixEpoch, Members = members });
        var identity = Substitute.For<IRecoveryReplicaIdentity>();
        identity.ReplicaId.Returns("r1");
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(true);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        var reader = new ReplicaRosterReader(
            bootState, status, new FakeTimeProvider(), identity, coordination, Options.Create(new CoordinationOptions()), clock, NullLogger<ReplicaRosterReader>.Instance);
        return await reader.ReadAsync();
    }

    [Fact]
    public async Task A_replica_whose_member_lease_is_valid_is_alive_whether_or_not_it_is_running()
    {
        var roster = await ReadAsync(Member("r1", "active", true), Member("r2", "draining", true));

        roster.Running.Should().BeEquivalentTo(["r1"]);
        roster.LeaseLive.Should().BeEquivalentTo(["r1", "r2"]);
    }

    [Fact]
    public async Task A_replica_whose_lease_has_ended_or_that_was_fenced_is_not_alive()
    {
        var roster = await ReadAsync(Member("r1", "active", true), Member("r2", "active", false), Member("r3", "fenced", false));

        roster.LeaseLive.Should().BeEquivalentTo(["r1"]);
    }
}
