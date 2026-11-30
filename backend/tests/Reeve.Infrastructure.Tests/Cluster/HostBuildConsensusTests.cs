using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Versioning;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class HostBuildConsensusTests
{
    private const string ThisBuild = "3.10.0+aaaaaaa";
    private const string OtherBuild = "3.9.0+bbbbbbb";

    private readonly IClusterStatus status = Substitute.For<IClusterStatus>();
    private readonly IReplicaIdentity identity = Substitute.For<IReplicaIdentity>();
    private readonly FakeTimeProvider clock = new();

    public HostBuildConsensusTests() => identity.ReplicaId.Returns("r0");

    private HostBuildConsensus Consensus() => new(status, identity, new Build(ThisBuild), clock, NullLogger<HostBuildConsensus>.Instance);

    private void Read(params ClusterMemberStatus[] members)
        => status.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ClusterStatusRead { ReadAt = DateTimeOffset.UnixEpoch, Members = members }));

    private static ClusterMemberStatus Member(
        string id, string build, string state = "active", bool leaseValid = true)
        => new()
        {
            ReplicaId = id,
            Epoch = 1,
            State = state,
            LeaseExpiresAt = DateTimeOffset.UnixEpoch,
            LeaseValid = leaseValid,
            AppliedSeq = 0,
            ServingSince = null,
            Version = build,
            Protocol = 1,
            Sections = [],
            Fences = [],
        };

    [Fact]
    public async Task One_replica_is_not_a_split()
    {
        Read(Member("r0", ThisBuild));

        (await Consensus().FindSplitAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Every_member_on_this_build_is_not_a_split()
    {
        Read(Member("r0", ThisBuild), Member("r1", ThisBuild, "joining"));

        (await Consensus().FindSplitAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task This_replica_is_checked_when_it_is_not_the_first_member()
    {
        Read(Member("r1", ThisBuild), Member("r0", ThisBuild));

        (await Consensus().FindSplitAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_peer_on_another_build_is_a_split_naming_both_builds()
    {
        Read(Member("r0", ThisBuild), Member("r1", OtherBuild));

        var split = await Consensus().FindSplitAsync(CancellationToken.None);

        split.Should().NotBeNull();
        split!.IsReadFault.Should().BeFalse();
        split.IsMissingSelf.Should().BeFalse();
        split.Description.Should().Contain(ThisBuild).And.Contain("r1").And.Contain(OtherBuild);
    }

    [Fact]
    public async Task A_joining_peer_on_another_build_is_a_split()
    {
        Read(Member("r0", ThisBuild), Member("r1", OtherBuild, "joining"));

        (await Consensus().FindSplitAsync(CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Builds_differing_only_in_the_stamp_are_a_split()
    {
        Read(Member("r0", ThisBuild), Member("r1", "3.10.0+ccccccc"));

        var split = await Consensus().FindSplitAsync(CancellationToken.None);

        split.Should().NotBeNull();
        split!.Description.Should().Contain("r1").And.Contain("3.10.0+ccccccc");
    }

    [Fact]
    public async Task Builds_differing_only_in_case_are_a_split()
    {
        Read(Member("r0", ThisBuild), Member("r1", ThisBuild.ToUpperInvariant()));

        (await Consensus().FindSplitAsync(CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Builds_differing_only_in_case_are_counted_apart()
    {
        Read(Member("r0", ThisBuild), Member("r1", ThisBuild.ToUpperInvariant()));

        var split = await Consensus().FindSplitAsync(CancellationToken.None);

        split!.Builds.Should().BeEquivalentTo([new HostBuildGroup(ThisBuild, 1), new HostBuildGroup(ThisBuild.ToUpperInvariant(), 1)]);
    }

    [Fact]
    public async Task A_row_whose_id_differs_from_this_replica_only_in_case_is_not_this_replica()
    {
        Read(Member("R0", ThisBuild));

        var split = await Consensus().FindSplitAsync(CancellationToken.None);

        split!.IsMissingSelf.Should().BeTrue();
    }

    [Fact]
    public async Task A_split_counts_the_replicas_on_each_build()
    {
        Read(Member("r0", ThisBuild), Member("r1", ThisBuild), Member("r2", OtherBuild));

        var split = await Consensus().FindSplitAsync(CancellationToken.None);

        split!.Builds.Should().BeEquivalentTo([new HostBuildGroup(ThisBuild, 2), new HostBuildGroup(OtherBuild, 1)]);
    }

    [Theory]
    [InlineData("fenced", true)]
    [InlineData("fenced", false)]
    [InlineData("draining", true)]
    [InlineData("draining", false)]
    [InlineData("active", false)]
    [InlineData("joining", false)]
    public async Task A_peer_that_is_not_leased_and_active_or_joining_is_not_counted(string state, bool leaseValid)
    {
        Read(Member("r0", ThisBuild), Member("r1", OtherBuild, state, leaseValid));

        (await Consensus().FindSplitAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_leased_peer_in_a_state_this_host_does_not_know_is_counted()
    {
        Read(Member("r0", ThisBuild), Member("r1", OtherBuild, "retiring"));

        (await Consensus().FindSplitAsync(CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Only_the_counted_members_appear_in_a_split()
    {
        Read(Member("r0", ThisBuild), Member("r1", OtherBuild), Member("r2", "1.0.0+dead", "fenced", false));

        var split = await Consensus().FindSplitAsync(CancellationToken.None);

        split!.Builds.Should().BeEquivalentTo([new HostBuildGroup(ThisBuild, 1), new HostBuildGroup(OtherBuild, 1)]);
        split.Description.Should().NotContain("r2");
    }

    [Fact]
    public async Task This_replica_without_a_row_is_a_split_marked_missing_self()
    {
        Read(Member("r1", ThisBuild));

        var split = await Consensus().FindSplitAsync(CancellationToken.None);

        split.Should().NotBeNull();
        split!.IsReadFault.Should().BeTrue();
        split.IsMissingSelf.Should().BeTrue();
    }

    [Theory]
    [InlineData("fenced", true)]
    [InlineData("draining", true)]
    [InlineData("active", false)]
    public async Task This_replica_not_leased_or_not_serving_is_a_split_marked_missing_self(string state, bool leaseValid)
    {
        Read(Member("r0", ThisBuild, state, leaseValid), Member("r1", ThisBuild));

        var split = await Consensus().FindSplitAsync(CancellationToken.None);

        split.Should().NotBeNull();
        split!.IsMissingSelf.Should().BeTrue();
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(TimeoutException))]
    public async Task A_status_read_fault_is_a_split_marked_as_a_read_fault(Type fault)
    {
        status.ReadAsync(Arg.Any<CancellationToken>()).ThrowsAsync((Exception)Activator.CreateInstance(fault, "db down")!);

        var split = await Consensus().FindSplitAsync(CancellationToken.None);

        split.Should().NotBeNull();
        split!.IsReadFault.Should().BeTrue();
        split.IsMissingSelf.Should().BeFalse();
    }

    [Fact]
    public async Task A_status_read_that_does_not_answer_in_time_is_a_split_marked_as_a_read_fault()
    {
        status.ReadAsync(Arg.Any<CancellationToken>()).Returns(call => HangUntilCancelled(call.Arg<CancellationToken>()));

        var pending = Consensus().FindSplitAsync(CancellationToken.None);
        clock.Advance(ClusterStatusReads.Bound);
        var split = await pending;

        split.Should().NotBeNull();
        split!.IsReadFault.Should().BeTrue();
        split.IsMissingSelf.Should().BeFalse();
    }

    private static async Task<ClusterStatusRead> HangUntilCancelled(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }

    [Fact]
    public async Task A_real_split_is_not_marked_as_a_read_fault()
    {
        Read(Member("r0", ThisBuild), Member("r1", OtherBuild));

        var split = await Consensus().FindSplitAsync(CancellationToken.None);

        split!.IsReadFault.Should().BeFalse();
    }

    [Fact]
    public async Task Cancellation_is_not_read_as_a_split()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        status.ReadAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException(cts.Token));

        var act = () => Consensus().FindSplitAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class Build(string informational) : IAppVersionProvider
    {
        public string InformationalVersion => informational;

        public SemVer Version => new(0, 0, 0);
    }
}
