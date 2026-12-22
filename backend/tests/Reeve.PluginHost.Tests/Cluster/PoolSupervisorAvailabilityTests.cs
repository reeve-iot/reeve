using AwesomeAssertions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolSupervisorAvailabilityTests
{
    private const string PoolId = "pool-availability";
    private const long Generation = 7;

    private static readonly InstanceBuild Build = new(InstanceMoveSilos.PluginType, "sha", null, 0);

    [Fact]
    public async Task Running_instances_of_a_silo_that_dies_run_again_on_the_remaining_silo_without_an_ensure_from_the_backend()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();
        await SupervisedOnLeavingAsync(silos, ids);

        await Guarded.For(silos.Leaving.KillAsync(), "the death of the leaving silo");
        foreach (var id in ids)
        {
            await Guarded.For(silos.WhenPulledAsync(InstanceMoveSilos.Target, id), "the spec pull of the start on the remaining silo");
        }

        await Guarded.For(silos.Probe.WaitForLineAsync("starting", ids.Count * 2), "the start of every instance on the remaining silo");
        foreach (var id in ids)
        {
            silos.Staying.Rig.Host.InstanceIds.Should().Contain(id);
            silos.Pulls.Where(pull => pull.Silo == InstanceMoveSilos.Target && pull.InstanceId == id).Should().ContainSingle();
        }
    }

    [Fact]
    public async Task An_instance_the_operator_stopped_is_not_started_on_the_remaining_silo_when_its_silo_dies()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var running = Guid.NewGuid();
        var stopped = Guid.NewGuid();
        var supervisor = await SupervisedOnLeavingAsync(silos, [running, stopped]);
        var answer = await Guarded.For(supervisor.Operate(stopped, new InstanceOperation.Stop(), Generation), "the operator stop");
        answer.Should().BeOfType<OperatorAnswer.Accepted>();

        await Guarded.For(silos.Leaving.KillAsync(), "the death of the leaving silo");
        await Guarded.For(silos.WhenPulledAsync(InstanceMoveSilos.Target, running), "the spec pull of the running instance on the remaining silo");

        var observed = await Guarded.For(supervisor.Observe(), "the observation of the supervisor");
        observed.Instances.Single(instance => instance.InstanceId == stopped).State.Should().BeOfType<InstanceState.Stopped>();
        silos.Pulls.Should().NotContain(pull => pull.Silo == InstanceMoveSilos.Target && pull.InstanceId == stopped);
    }

    [Fact]
    public async Task A_retry_under_way_when_the_silo_of_the_supervisor_dies_backs_off_on_the_remaining_silo()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var id = Guid.NewGuid();
        var supervisor = await RetryingUnderLeavingAsync(silos, id);

        await Guarded.For(silos.Leaving.KillAsync(), "the death of the leaving silo");
        var observed = await Guarded.For(supervisor.Observe(), "the observation of the next supervisor");
        silos.ReleaseSpecsOn(InstanceMoveSilos.Source);
        silos.ReleaseSpecsOn(InstanceMoveSilos.Target);

        observed.Instances.Single().State.Should().BeOfType<InstanceState.Failed>();
    }

    [Fact]
    public async Task A_retry_under_way_when_the_silo_of_the_supervisor_stops_gracefully_goes_on_under_the_next_supervisor()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var id = Guid.NewGuid();
        var supervisor = await RetryingUnderLeavingAsync(silos, id);

        await Guarded.For(silos.Leaving.StopGracefullyAsync(), "the graceful stop of the leaving silo");
        var observed = await Guarded.For(supervisor.Observe(), "the observation of the next supervisor");
        silos.ReleaseSpecsOn(InstanceMoveSilos.Source);
        silos.ReleaseSpecsOn(InstanceMoveSilos.Target);

        observed.Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
    }

    private static async Task<IPoolSupervisorGrain> RetryingUnderLeavingAsync(InstanceMoveSilos silos, Guid id)
    {
        silos.RefuseSpecsOn(InstanceMoveSilos.Source);
        silos.RefuseSpecsOn(InstanceMoveSilos.Target);
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Staying, () => silos.GrainOn(silos.Staying, id).Health()), "the activation of the instance on the remaining silo");
        var supervisor = silos.Staying.Grains.GetGrain<IPoolSupervisorGrain>(PoolId);
        var desired = new DesiredInstances(Generation, [new DesiredInstance(id, Build)]);
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => supervisor.Ensure(desired)), "the ensure that places the supervisor on the leaving silo");
        var failed = await Guarded.For(supervisor.Operate(id, new InstanceOperation.Start(), Generation), "the failure of the first start");
        failed.Should().BeOfType<OperatorAnswer.Refused>();
        silos.HoldSpecsOn(InstanceMoveSilos.Source);
        silos.HoldSpecsOn(InstanceMoveSilos.Target);
        var retried = await Guarded.For(supervisor.Ensure(desired), "the ensure that starts the instance again");
        retried.Instances.Single().State.Should().BeOfType<InstanceState.Starting>();
        return supervisor;
    }

    private static async Task<IPoolSupervisorGrain> SupervisedOnLeavingAsync(InstanceMoveSilos silos, IReadOnlyList<Guid> ids)
    {
        foreach (var id in ids)
        {
            var started = await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => silos.GrainOn(silos.Leaving, id).Start(Build, Generation)), "the start on the leaving silo");
            started.Should().BeOfType<InstanceState.Running>();
        }

        var supervisor = silos.Staying.Grains.GetGrain<IPoolSupervisorGrain>(PoolId);
        var desired = new DesiredInstances(Generation, [.. ids.Select(id => new DesiredInstance(id, Build))]);
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Staying, () => supervisor.Ensure(desired)), "the ensure that places the supervisor on the remaining silo");
        foreach (var id in ids)
        {
            var answer = await Guarded.For(supervisor.Operate(id, new InstanceOperation.Start(), Generation), "the settling of the instance in the supervisor");
            answer.Should().BeOfType<OperatorAnswer.Accepted>();
        }

        return supervisor;
    }
}
