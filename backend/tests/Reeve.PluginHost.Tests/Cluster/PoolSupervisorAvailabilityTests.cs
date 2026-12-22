using AwesomeAssertions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolSupervisorAvailabilityTests
{
    private const string PoolId = "pool-availability";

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
    public async Task An_instance_the_backend_no_longer_wants_is_not_started_on_the_remaining_silo_when_its_silo_dies()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var running = Guid.NewGuid();
        var stopped = Guid.NewGuid();
        var supervisor = await SupervisedOnLeavingAsync(silos, [running, stopped]);
        await Guarded.For(supervisor.Ensure(new DesiredInstances([new DesiredInstance(running, Build)])), "the set without the stopped instance");
        await Guarded.For(GoneAsync(supervisor, stopped), "the stop of the instance");

        await Guarded.For(silos.Leaving.KillAsync(), "the death of the leaving silo");
        await Guarded.For(silos.WhenPulledAsync(InstanceMoveSilos.Target, running), "the spec pull of the running instance on the remaining silo");

        var observed = await Guarded.For(supervisor.Observe(), "the observation of the supervisor");
        observed.Instances.Should().NotContain(instance => instance.InstanceId == stopped);
        silos.Pulls.Should().NotContain(pull => pull.Silo == InstanceMoveSilos.Target && pull.InstanceId == stopped);
    }

    private static async Task GoneAsync(IPoolSupervisorGrain supervisor, Guid instanceId)
    {
        while ((await supervisor.Observe()).Instances.Any(instance => instance.InstanceId == instanceId))
        {
            await Task.Yield();
        }
    }

    private static async Task<IPoolSupervisorGrain> SupervisedOnLeavingAsync(InstanceMoveSilos silos, IReadOnlyList<Guid> ids)
    {
        foreach (var id in ids)
        {
            var started = await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => silos.GrainOn(silos.Leaving, id).Start(Build)), "the start on the leaving silo");
            started.Should().BeOfType<InstanceState.Running>();
        }

        var supervisor = silos.Staying.Grains.GetGrain<IPoolSupervisorGrain>(PoolId);
        var desired = new DesiredInstances([.. ids.Select(id => new DesiredInstance(id, Build))]);
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Staying, () => supervisor.Ensure(desired)), "the ensure that places the supervisor on the remaining silo");
        foreach (var id in ids)
        {
            var answer = await Guarded.For(supervisor.Operate(id, new InstanceOperation.Start()), "the settling of the instance in the supervisor");
            answer.Should().BeOfType<OperatorAnswer.Accepted>();
        }

        return supervisor;
    }
}
