using AwesomeAssertions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolSupervisorSpreadTests
{
    private const string PoolId = "pool-spread";
    private const long Generation = 7;

    private static readonly InstanceBuild Build = new(InstanceMoveSilos.PluginType, "sha", null, 0);

    [Fact]
    public async Task Instances_that_all_run_on_one_silo_are_spread_over_both_and_a_second_spread_moves_nothing()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();
        var supervisor = await SupervisedOnLeavingAsync(silos, ids);

        var first = await Guarded.For(supervisor.Spread(), "the spread");
        await Guarded.For(silos.Probe.WaitForLineAsync(InstanceMoveSilos.RestoredDrain, 2), "the restore of the moved drains");
        var moved = silos.Pulls.Where(pull => pull.Silo == InstanceMoveSilos.Target).Select(pull => pull.InstanceId).ToList();
        foreach (var id in moved)
        {
            await Guarded.For(supervisor.Operate(id, new InstanceOperation.Start(), Generation), "the settling of a moved instance");
        }

        var second = await Guarded.For(supervisor.Spread(), "the second spread");

        first.Should().Be(new SpreadAnswer.Moving(2));
        second.Should().Be(new SpreadAnswer.Moving(0));
        moved.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        silos.Staying.Rig.Host.InstanceIds.Should().BeEquivalentTo(moved);
        silos.Leaving.Rig.Host.InstanceIds.Should().BeEquivalentTo(ids.Except(moved));
    }

    [Fact]
    public async Task While_moved_instances_start_the_supervisor_reports_them_as_starting_and_refuses_a_second_spread()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();
        var supervisor = await SupervisedOnLeavingAsync(silos, ids);
        var before = await Guarded.For(supervisor.Observe(), "the observation before the spread");
        silos.HoldSpecsOn(InstanceMoveSilos.Target);

        var first = await Guarded.For(supervisor.Spread(), "the spread");
        var during = await Guarded.For(supervisor.Observe(), "the observation during the move");
        var second = await Guarded.For(supervisor.Spread(), "the second spread");

        first.Should().Be(new SpreadAnswer.Moving(2));
        var moving = during.Instances.Where(instance => instance.State is InstanceState.Starting).Select(instance => instance.InstanceId).ToList();
        moving.Should().HaveCount(2);
        second.Should().BeOfType<SpreadAnswer.Refused>().Which.Code.Should().Be(SpreadRefusals.UnderWayCode);

        silos.ReleaseSpecsOn(InstanceMoveSilos.Target);
        foreach (var id in moving)
        {
            await Guarded.For(supervisor.Operate(id, new InstanceOperation.Start(), Generation), "the settling of a moved instance");
        }

        var after = await Guarded.For(supervisor.Observe(), "the observation after the move");
        foreach (var id in moving)
        {
            var instance = after.Instances.Single(candidate => candidate.InstanceId == id);
            instance.State.Should().BeOfType<InstanceState.Running>();
            instance.Incarnation.Should().NotBe(before.Instances.Single(candidate => candidate.InstanceId == id).Incarnation);
        }
    }

    [Fact]
    public async Task A_pool_with_one_active_replica_refuses_the_spread()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var supervisor = silos.Staying.Grains.GetGrain<IPoolSupervisorGrain>(PoolId);
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Staying, () => supervisor.Observe()), "the activation of the supervisor");
        await Guarded.For(silos.Leaving.StopGracefullyAsync(), "the graceful stop of the other silo");
        await Guarded.For(silos.Staying.WhenNoLongerActiveAsync(silos.Leaving.Address), "the departure of the other silo");

        var answer = await Guarded.For(supervisor.Spread(), "the spread");

        answer.Should().BeOfType<SpreadAnswer.Refused>().Which.Code.Should().Be(SpreadRefusals.TooFewReplicasCode);
    }

    [Fact]
    public async Task A_pool_whose_active_replicas_run_different_builds_refuses_the_spread_and_moves_nothing()
    {
        await using var silos = await InstanceMoveSilos.StartAsync(builds: ("1.0.0", "2.0.0"));
        var ids = Enumerable.Range(0, 2).Select(_ => Guid.NewGuid()).ToList();
        var supervisor = await SupervisedOnLeavingAsync(silos, ids);

        var answer = await Guarded.For(supervisor.Spread(), "the spread");

        answer.Should().BeOfType<SpreadAnswer.Refused>().Which.Code.Should().Be(SpreadRefusals.MixedBuildsCode);
        silos.Leaving.Rig.Host.InstanceIds.Should().BeEquivalentTo(ids);
    }

    private static async Task<IPoolSupervisorGrain> SupervisedOnLeavingAsync(InstanceMoveSilos silos, IReadOnlyList<Guid> ids)
    {
        foreach (var id in ids)
        {
            await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => silos.GrainOn(silos.Leaving, id).Start(Build, Generation)), "the start on the first silo");
        }

        var supervisor = silos.Staying.Grains.GetGrain<IPoolSupervisorGrain>(PoolId);
        var desired = new DesiredInstances(Generation, [.. ids.Select(id => new DesiredInstance(id, Build))]);
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Staying, () => supervisor.Ensure(desired)), "the ensure of the desired instances");
        foreach (var id in ids)
        {
            await Guarded.For(supervisor.Operate(id, new InstanceOperation.Start(), Generation), "the settling of the instance in the supervisor");
        }

        return supervisor;
    }
}
