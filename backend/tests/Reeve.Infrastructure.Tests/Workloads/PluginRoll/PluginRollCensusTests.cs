using AwesomeAssertions;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class PluginRollCensusTests
{
    [Fact]
    public async Task Every_replica_of_the_fleet_enters_the_census_with_the_process_id_it_reports()
    {
        var own = Guid.NewGuid();
        var peer = Guid.NewGuid();
        var fleet = FixedFleetReports.Of(Replica("reeve-0", own), Replica("reeve-1", peer));

        var census = await new PluginRollCensus(fleet).ReadAsync();

        census.Should().Equal(new RollCensusMember("reeve-0", own), new RollCensusMember("reeve-1", peer));
    }

    [Fact]
    public async Task A_replica_restarted_as_a_new_process_changes_its_census_entry()
    {
        var after = Guid.NewGuid();
        var fleet = FixedFleetReports.Of(Replica("reeve-0", Guid.NewGuid()), Replica("reeve-1", Guid.NewGuid()));
        var first = await new PluginRollCensus(fleet).ReadAsync();

        fleet.Set(Report("reeve-1", after));
        var second = await new PluginRollCensus(fleet).ReadAsync();

        second[0].Should().Be(first[0]);
        second[1].Should().Be(new RollCensusMember("reeve-1", after)).And.NotBe(first[1]);
    }

    [Fact]
    public async Task A_replica_that_does_not_answer_makes_the_census_incomplete()
    {
        var fleet = FixedFleetReports.Of(Replica("reeve-0", Guid.NewGuid()), ("reeve-1", null));

        var read = () => new PluginRollCensus(fleet).ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reeve-1*incomplete*");
    }

    [Fact]
    public async Task A_fleet_that_cannot_be_read_throws()
    {
        var fleet = new FixedFleetReports { Failure = new InvalidOperationException("no fleet") };

        var read = () => new PluginRollCensus(fleet).ReadAsync();

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("no fleet");
    }

    private static (string ReplicaId, ReplicaStatusReport? Report) Replica(string replicaId, Guid processId) =>
        (replicaId, Report(replicaId, processId));

    private static ReplicaStatusReport Report(string replicaId, Guid processId) => new(
        replicaId, "8.2.3", DateTimeOffset.UnixEpoch, true, [], [], true, [], null, null, DateTimeOffset.UnixEpoch, processId);
}
