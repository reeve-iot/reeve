using AwesomeAssertions;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Fleet;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.BackendCluster.Fleet;

public sealed class FleetReportsTests
{
    private readonly FakeBackendReplicas replicas = new("reeve-0");
    private readonly FakeReplicaRequests requests = new();

    [Fact]
    public async Task A_replica_that_answers_is_listed_with_its_report_a_silent_one_without_and_a_gone_one_not_at_all()
    {
        replicas.Active = [replicas.Self, Replica("reeve-1"), Replica("reeve-2"), Replica("reeve-3")];
        requests.Answer<ReadReplicaReport, ReplicaStatusReport>((replicaId, _) => replicaId switch
        {
            "reeve-2" => new ReplicaAnswer<ReplicaStatusReport>.NoAnswer(),
            "reeve-3" => new ReplicaAnswer<ReplicaStatusReport>.Gone(),
            _ => new ReplicaAnswer<ReplicaStatusReport>.Answered(ReportOf(replicaId)),
        });

        var fleet = await new FleetReports(replicas, requests).ReadAsync(CancellationToken.None);

        fleet.Active.Should().Equal("reeve-0", "reeve-1", "reeve-2");
        fleet.Silent.Should().Equal("reeve-2");
        fleet.Reports.Keys.Should().BeEquivalentTo("reeve-0", "reeve-1");
        fleet.Replicas.Where(replica => replica.IsCurrent).Should().ContainSingle().Which.ReplicaId.Should().Be("reeve-0");
        fleet.Replicas.Single(replica => replica.ReplicaId == "reeve-1").Address.Should().Be("10.0.0.1");
    }

    [Fact]
    public async Task A_reader_that_gives_up_ends_the_read()
    {
        var read = () => new FleetReports(replicas, requests).ReadAsync(new CancellationToken(true));

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private static ReplicaInfo Replica(string replicaId) => new(replicaId, "1.0.0", "10.0.0.1", DateTimeOffset.UnixEpoch);

    private static ReplicaStatusReport ReportOf(string replicaId) => new(
        replicaId, "1.0.0", DateTimeOffset.UnixEpoch, false, null, true, [], [], true, [], null, null, DateTimeOffset.UnixEpoch, null);
}
