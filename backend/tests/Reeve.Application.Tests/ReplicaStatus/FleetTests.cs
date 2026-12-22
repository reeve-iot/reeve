using AwesomeAssertions;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Application.Tests.ReplicaStatus;

public sealed class FleetTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 10, 0, 0, TimeSpan.Zero);

    private static ReplicaStatusReport ReportOf(string id) =>
        new(id, "1.6.0", Now, false, null, true, [], [], true, [], 0, Now, Now, []);

    private static FleetReplica Replica(string id, bool answered) =>
        new(id, "1.6.0", "192.0.2.1:11111", Now, false, answered ? ReportOf(id) : null);

    [Fact]
    public void A_replica_without_a_report_is_active_and_silent()
    {
        var fleet = new Fleet([Replica("reeve-2", true), Replica("reeve-1", false), Replica("reeve-0", true)]);

        fleet.Replicas.Select(replica => replica.ReplicaId).Should().Equal("reeve-0", "reeve-1", "reeve-2");
        fleet.Active.Should().Equal("reeve-0", "reeve-1", "reeve-2");
        fleet.Silent.Should().Equal("reeve-1");
        fleet.Reports.Keys.Should().BeEquivalentTo("reeve-0", "reeve-2");
        fleet.Reports["reeve-2"].ReplicaId.Should().Be("reeve-2");
    }
}
