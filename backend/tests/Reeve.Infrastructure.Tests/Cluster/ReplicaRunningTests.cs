using AwesomeAssertions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class ReplicaRunningTests
{
    [Fact]
    public void A_replica_with_no_row_is_not_running() => ReplicaRunning.IsRunning(null).Should().BeFalse();

    [Theory]
    [InlineData("joining", true, true)]
    [InlineData("joining", false, false)]
    [InlineData("active", true, true)]
    [InlineData("active", false, false)]
    [InlineData("fenced", false, true)]
    [InlineData("fenced", true, true)]
    [InlineData("draining", false, false)]
    [InlineData("draining", true, false)]
    public void A_row_reads_as_running_by_its_state_and_lease(string state, bool leaseValid, bool running) =>
        ReplicaRunning.IsRunning(Member("b", state, leaseValid)).Should().Be(running);

    [Fact]
    public void A_state_this_host_does_not_know_reads_as_running() =>
        ReplicaRunning.IsRunning(Member("b", "retiring", leaseValid: false)).Should().BeTrue();

    [Fact]
    public void The_roster_lookup_finds_the_named_replica_only()
    {
        var roster = Roster(Member("a", "active", true), Member("b", "draining", true));

        ReplicaRunning.IsRunning(roster, "a").Should().BeTrue();
        ReplicaRunning.IsRunning(roster, "b").Should().BeFalse();
        ReplicaRunning.IsRunning(roster, "c").Should().BeFalse();
    }

    [Fact]
    public void Running_peers_are_the_running_members_other_than_this_replica()
    {
        var roster = Roster(
            Member("a", "active", true),
            Member("b", "active", true),
            Member("c", "fenced", false),
            Member("d", "active", false),
            Member("e", "draining", true),
            Member("f", "joining", true));

        ReplicaRunning.RunningPeers(roster, "a").Should().Equal("b", "c", "f");
    }

    private static readonly DateTimeOffset ReadAt = new(2026, 11, 12, 8, 0, 0, TimeSpan.Zero);

    private static ClusterMemberStatus Ended(string state, TimeSpan agoAtRead, bool leaseValid = false) =>
        Member("b", state, leaseValid) with { LeaseExpiresAt = ReadAt - agoAtRead };

    [Fact]
    public void A_fenced_row_whose_lease_ended_exactly_the_grace_ago_still_counts_for_agreement() =>
        ReplicaRunning.CountsForAgreement(Ended("fenced", ReplicaRunning.FencedAgreementGrace), ReadAt).Should().BeTrue();

    [Fact]
    public void A_fenced_row_whose_lease_ended_a_millisecond_past_the_grace_does_not_count_for_agreement() =>
        ReplicaRunning.CountsForAgreement(Ended("fenced", ReplicaRunning.FencedAgreementGrace + TimeSpan.FromMilliseconds(1)), ReadAt).Should().BeFalse();

    [Fact]
    public void An_old_fenced_row_still_reads_as_running() =>
        ReplicaRunning.IsRunning(Ended("fenced", TimeSpan.FromHours(3))).Should().BeTrue();

    [Theory]
    [InlineData("joining", true, true)]
    [InlineData("active", true, true)]
    [InlineData("draining", true, false)]
    [InlineData("active", false, false)]
    [InlineData("joining", false, false)]
    public void Only_a_running_row_counts_for_agreement_and_a_valid_lease_is_never_aged_out(string state, bool leaseValid, bool counts) =>
        ReplicaRunning.CountsForAgreement(Ended(state, TimeSpan.FromHours(3), leaseValid), ReadAt).Should().Be(counts);

    [Fact]
    public void A_missing_row_does_not_count_for_agreement() => ReplicaRunning.CountsForAgreement(null, ReadAt).Should().BeFalse();

    internal static ClusterStatusRead Roster(params ClusterMemberStatus[] members) =>
        new() { ReadAt = DateTimeOffset.UnixEpoch, Members = members };

    internal static ClusterMemberStatus Member(string replicaId, string state, bool leaseValid) => new()
    {
        ReplicaId = replicaId,
        Epoch = 1,
        State = state,
        LeaseExpiresAt = DateTimeOffset.UnixEpoch,
        LeaseValid = leaseValid,
        AppliedSeq = 0,
        ServingSince = null,
        Version = "test",
        Protocol = 1,
        Sections = [],
        Fences = [],
    };
}
