using System.Collections.Immutable;
using System.Net;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendReplicasTests
{
    private static readonly SiloAddress Own = Silo(1, 100);

    private readonly BackendReplicas replicas = new(new BackendSiloName("1.0.0", "own"), NullLogger<BackendReplicas>.Instance);
    private readonly IClusterMembershipService membership = Substitute.For<IClusterMembershipService>();
    private readonly Channel<ClusterMembershipSnapshot> updates = Channel.CreateUnbounded<ClusterMembershipSnapshot>();
    private int changes;

    public BackendReplicasTests()
    {
        replicas.Changed += () => changes++;
        membership.CurrentSnapshot.Returns(Snapshot());
        membership.MembershipUpdates.Returns(updates.Reader.ReadAllAsync());
    }

    [Fact]
    public async Task Only_active_members_are_listed_and_only_a_change_of_them_is_raised()
    {
        await FollowAsync(
            Snapshot((Silo(2, 200), SiloStatus.Joining, "peer")),
            Snapshot((Silo(2, 200), SiloStatus.Active, "peer")),
            Snapshot((Silo(2, 200), SiloStatus.Active, "peer"), (Silo(3, 300), SiloStatus.Dead, "gone")));

        changes.Should().Be(1);
        replicas.Active.Should().Equal(
            replicas.Self,
            new ReplicaInfo("peer", "1.0.0", "10.0.0.2", new DateTimeOffset(2022, 1, 1, 0, 3, 20, TimeSpan.Zero)));
    }

    [Fact]
    public async Task Peers_that_are_active_when_the_silo_joins_are_listed_and_raised_at_once()
    {
        membership.CurrentSnapshot.Returns(Snapshot((Silo(2, 200), SiloStatus.Active, "peer")));

        await FollowAsync();

        changes.Should().Be(1);
        replicas.Active.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_newest_silo_of_a_replica_is_the_one_that_is_addressed()
    {
        await FollowAsync(Snapshot((Silo(3, 300), SiloStatus.Active, "peer"), (Silo(2, 200), SiloStatus.Active, "peer")));

        replicas.AddressOf("peer").Should().Be(Silo(3, 300));
        replicas.AddressOf("own").Should().Be(Own);
        replicas.AddressOf("unknown").Should().BeNull();
    }

    [Fact]
    public async Task A_handler_that_throws_neither_stops_the_other_handlers_nor_the_next_change()
    {
        var after = 0;
        replicas.Changed += () => throw new InvalidOperationException("broken handler");
        replicas.Changed += () => after++;

        await FollowAsync(Snapshot((Silo(2, 200), SiloStatus.Active, "peer")), Snapshot());

        after.Should().Be(2);
        replicas.Active.Should().Equal(replicas.Self);
    }

    private async Task FollowAsync(params ClusterMembershipSnapshot[] snapshots)
    {
        foreach (var snapshot in snapshots)
        {
            updates.Writer.TryWrite(snapshot);
        }

        updates.Writer.Complete();
        await replicas.FollowAsync(Own, membership, CancellationToken.None);
    }

    private static SiloAddress Silo(byte host, int generation) =>
        SiloAddress.New(new IPEndPoint(new IPAddress([10, 0, 0, host]), 11111), generation);

    private static ClusterMembershipSnapshot Snapshot(params (SiloAddress Silo, SiloStatus Status, string ReplicaId)[] others) =>
        new(
            others.Append((Silo: Own, Status: SiloStatus.Active, ReplicaId: "own"))
                .ToImmutableDictionary(
                    member => member.Silo,
                    member => new ClusterMember(member.Silo, member.Status, new BackendSiloName("1.0.0", member.ReplicaId).Format())),
            new MembershipVersion(1));
}
