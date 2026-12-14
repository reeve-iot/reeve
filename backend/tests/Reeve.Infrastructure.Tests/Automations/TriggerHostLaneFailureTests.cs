using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerHostLaneFailureTests
{
    [Fact]
    public async Task A_host_lane_failure_is_cleared_when_the_session_of_its_pool_ends_here()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Pooled.FailStartWith = new InvalidOperationException("the pool refused the arm");
        var row = rig.Add(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.EveryReplica);
        rig.Runner.ArmFailures.Should().ContainKey(row.Id);

        rig.PoolBecomesSingleCopyHostedElsewhere();
        await rig.PassAsync(TriggerLoop.EveryReplica);

        rig.Runner.ArmFailures.Should().NotContainKey(row.Id);
    }

    [Fact]
    public async Task A_leader_lane_failure_is_not_cleared_by_the_every_replica_loop_but_by_the_leader_loop()
    {
        var rig = new TriggerLaneRig();
        rig.Leader.FailStartWith = new InvalidOperationException("the trigger cannot start");
        var row = rig.Add(TriggerLaneRig.LeaderTypeId);
        await rig.PassAsync(TriggerLoop.Leader);
        rig.Runner.ArmFailures.Should().ContainKey(row.Id);

        rig.Remove(row);
        await rig.PassAsync(TriggerLoop.EveryReplica);
        rig.Runner.ArmFailures.Should().ContainKey(row.Id);

        await rig.PassAsync(TriggerLoop.Leader);

        rig.Runner.ArmFailures.Should().NotContainKey(row.Id);
    }

    [Fact]
    public async Task A_host_lane_failure_of_a_pool_hosted_elsewhere_is_not_cleared_by_the_leader_loop()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Pooled.FailStartWith = new InvalidOperationException("the pool refused the arm");
        var row = rig.Add(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.EveryReplica);

        await rig.PassAsync(TriggerLoop.Leader);

        rig.Runner.ArmFailures.Should().ContainKey(row.Id);
    }

    [Fact]
    public async Task A_declared_trigger_type_the_registry_lost_is_recorded_as_not_registered_at_the_pool_host()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedHere();
        var row = rig.Add(TriggerLaneRig.UnregisteredPooledTypeId);

        await rig.PassAsync(TriggerLoop.EveryReplica);

        rig.Runner.ArmFailures[row.Id].Reason.Should().Be(TriggerArmFailureReason.TypeNotRegistered);
    }

    [Fact]
    public async Task A_declared_trigger_type_the_registry_lost_is_not_armed_or_recorded_at_a_replica_that_does_not_host_the_pool()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedElsewhere();
        var row = rig.Add(TriggerLaneRig.UnregisteredPooledTypeId);

        await rig.PassesAsync(3, TriggerLoop.Leader, TriggerLoop.EveryReplica);

        rig.Runner.ArmFailures.Should().NotContainKey(row.Id);
    }
}
