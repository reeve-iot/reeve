using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerLanesTests
{
    [Theory]
    [InlineData(TriggerLaneRig.PooledTypeId, TriggerLane.Leader)]
    [InlineData(TriggerLaneRig.UnregisteredPooledTypeId, TriggerLane.Leader)]
    [InlineData("StateChange", TriggerLane.Feed)]
    [InlineData("CameraMotion", TriggerLane.Feed)]
    [InlineData("Cron", TriggerLane.Leader)]
    [InlineData("plugin.trigger", TriggerLane.Leader)]
    public void A_trigger_type_lies_in_the_feed_lane_when_its_events_arrive_at_the_replica_that_ingests_them_and_in_the_leader_lane_otherwise(
        string triggerTypeId, TriggerLane expected)
    {
        TriggerLanes.LaneOf(triggerTypeId).Should().Be(expected);
    }

    [Fact]
    public void A_row_lies_in_the_lane_of_its_type()
    {
        var row = new TriggerSyncRow(Guid.NewGuid(), Guid.NewGuid(), TriggerLaneRig.PooledTypeId, "{}", Guid.NewGuid(), null, false, Guid.NewGuid());

        TriggerLanes.LaneOf(row).Should().Be(TriggerLane.Leader);
    }

    [Theory]
    [InlineData(TriggerLoop.Leader, TriggerLane.Leader, true)]
    [InlineData(TriggerLoop.Leader, TriggerLane.Feed, true)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Feed, true)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Leader, false)]
    public void A_loop_arms_the_lanes_it_owns(TriggerLoop loop, TriggerLane lane, bool arms)
    {
        TriggerLanes.Arms(loop, lane).Should().Be(arms);
    }
}
