using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerLanesTests
{
    public static TheoryData<string, string?, string, string?, TriggerLane> Placements => new()
    {
        { TriggerLaneRig.PooledTypeId, TriggerLaneRig.PooledOwnerId, TriggerLaneRig.PoolId, TriggerLaneRig.PoolId, TriggerLane.Host },
        { TriggerLaneRig.PooledTypeId, TriggerLaneRig.PooledOwnerId, TriggerLaneRig.PoolId, null, TriggerLane.Leader },
        { TriggerLaneRig.PooledTypeId, TriggerLaneRig.PooledOwnerId, PoolIds.Default, TriggerLaneRig.PoolId, TriggerLane.Leader },
        { "StateChange", TriggerLaneRig.PooledOwnerId, TriggerLaneRig.PoolId, TriggerLaneRig.PoolId, TriggerLane.Feed },
        { "Cron", null, TriggerLaneRig.PoolId, TriggerLaneRig.PoolId, TriggerLane.Leader },
        { "wasm.trigger", null, TriggerLaneRig.PoolId, TriggerLaneRig.PoolId, TriggerLane.Leader },
    };

    [Theory]
    [MemberData(nameof(Placements))]
    public void A_trigger_type_lies_in_the_lane_its_declaring_pool_and_the_cluster_give_it(
        string triggerTypeId, string? declaredOwner, string assignedPool, string? singleCopyPool, TriggerLane expected)
    {
        var rule = FixedPoolHostRule.Never();
        if (singleCopyPool is not null)
        {
            rule.SingleCopyHeldHere(singleCopyPool);
        }

        var assignments = new FixedPoolAssignments();
        if (declaredOwner is not null)
        {
            assignments.Assign(declaredOwner, assignedPool);
        }

        var lanes = TestTriggerSync.Lanes(rule, assignments, _ => declaredOwner, clustered: singleCopyPool is not null);

        lanes.LaneOf(triggerTypeId).Should().Be(expected);
    }

    [Fact]
    public void A_row_lies_in_the_lane_of_its_type()
    {
        var rule = FixedPoolHostRule.Never().SingleCopyHeldHere(TriggerLaneRig.PoolId);
        var assignments = new FixedPoolAssignments();
        assignments.Assign(TriggerLaneRig.PooledOwnerId, TriggerLaneRig.PoolId);
        var lanes = TestTriggerSync.Lanes(rule, assignments, _ => TriggerLaneRig.PooledOwnerId, clustered: true);
        var row = new TriggerSyncRow(Guid.NewGuid(), Guid.NewGuid(), TriggerLaneRig.PooledTypeId, "{}", Guid.NewGuid(), null, false, Guid.NewGuid());

        lanes.LaneOf(row).Should().Be(TriggerLane.Host);
    }

    [Theory]
    [InlineData(TriggerLoop.Leader, TriggerLane.Leader, true)]
    [InlineData(TriggerLoop.Leader, TriggerLane.Feed, true)]
    [InlineData(TriggerLoop.Leader, TriggerLane.Host, false)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Feed, true)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Host, true)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Leader, false)]
    public void Each_loop_arms_its_own_lanes(TriggerLoop loop, TriggerLane lane, bool arms) =>
        TriggerLanes.Arms(loop, lane).Should().Be(arms);

    [Theory]
    [InlineData(TriggerLoop.Leader, TriggerLane.Leader, true)]
    [InlineData(TriggerLoop.Leader, TriggerLane.Feed, false)]
    [InlineData(TriggerLoop.Leader, TriggerLane.Host, false)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Feed, true)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Host, true)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Leader, false)]
    public void Each_loop_stops_only_the_lanes_that_belong_to_it(TriggerLoop loop, TriggerLane lane, bool stops) =>
        TriggerLanes.Stops(loop, lane).Should().Be(stops);

    [Theory]
    [InlineData(TriggerLoop.Leader, TriggerLane.Leader, true)]
    [InlineData(TriggerLoop.Leader, TriggerLane.Feed, true)]
    [InlineData(TriggerLoop.Leader, TriggerLane.Host, false)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Host, true)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Feed, false)]
    [InlineData(TriggerLoop.EveryReplica, TriggerLane.Leader, false)]
    public void Each_loop_drains_the_type_restarts_of_its_own_lanes(TriggerLoop loop, TriggerLane lane, bool drains) =>
        TriggerLanes.Drains(loop, lane).Should().Be(drains);
}
