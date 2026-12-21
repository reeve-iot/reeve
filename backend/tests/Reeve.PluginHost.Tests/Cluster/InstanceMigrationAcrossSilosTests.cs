using AwesomeAssertions;
using Orleans.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class InstanceMigrationAcrossSilosTests
{
    private static readonly InstanceBuild Build = new(InstanceMoveSilos.PluginType, "sha", null, 0);

    [Fact]
    public async Task Running_instances_run_again_on_the_remaining_silo_with_their_build_generation_and_drain_when_their_silo_stops_gracefully()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var ids = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
        {
            var started = await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => silos.GrainOn(silos.Leaving, id).Start(Build, 7)), "the start on the leaving silo");
            started.Should().BeOfType<InstanceState.Running>();
        }

        await Guarded.For(silos.Leaving.StopGracefullyAsync(), "the graceful stop of the leaving silo");
        await Guarded.For(silos.Probe.WaitForLineAsync(InstanceMoveSilos.RestoredDrain, ids.Count), "the restore of every drain on the remaining silo");

        foreach (var id in ids)
        {
            var health = await Guarded.For(silos.GrainOn(silos.Staying, id).Health(), "the health on the remaining silo");
            health.Status.Should().Be(InstanceHealthStatus.Healthy);
            silos.Staying.Rig.Host.InstanceIds.Should().Contain(id);
            silos.Leaving.Rig.Host.InstanceIds.Should().NotContain(id);
            silos.Pulls.Where(pull => pull.Silo == InstanceMoveSilos.Target && pull.InstanceId == id).Should().ContainSingle()
                .Which.Should().Be(new SpecPull(InstanceMoveSilos.Target, id, 7, InstanceMoveSilos.PluginType, "sha"));
        }
    }

    [Fact]
    public async Task The_graceful_stop_of_one_silo_leaves_the_instances_that_run_on_the_other_silo_untouched()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var moving = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();
        var staying = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in moving)
        {
            await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => silos.GrainOn(silos.Leaving, id).Start(Build, 7)), "the start on the leaving silo");
        }

        foreach (var id in staying)
        {
            await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Staying, () => silos.GrainOn(silos.Staying, id).Start(Build, 7)), "the start on the remaining silo");
        }

        await Guarded.For(silos.Leaving.StopGracefullyAsync(), "the graceful stop of the leaving silo");
        await Guarded.For(silos.Probe.WaitForLineAsync(InstanceMoveSilos.RestoredDrain, moving.Count), "the restore of the moved drains");

        foreach (var id in staying)
        {
            var health = await Guarded.For(silos.GrainOn(silos.Staying, id).Health(), "the health of an instance that stayed");
            health.Status.Should().Be(InstanceHealthStatus.Healthy);
            silos.Pulls.Where(pull => pull.Silo == InstanceMoveSilos.Target && pull.InstanceId == id).Should().ContainSingle();
        }

        silos.Probe.Lines().Count(line => line == "stopping").Should().Be(moving.Count);
        silos.Probe.Lines().Count(line => line == "starting").Should().Be(moving.Count + moving.Count + staying.Count);
    }

    [Fact]
    public async Task An_instance_that_was_stopped_before_its_silo_stops_is_not_started_on_the_remaining_silo()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var id = Guid.NewGuid();
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => silos.GrainOn(silos.Leaving, id).Start(Build, 7)), "the start on the leaving silo");
        await Guarded.For(silos.GrainOn(silos.Leaving, id).Stop(), "the stop on the leaving silo");

        await Guarded.For(silos.Leaving.StopGracefullyAsync(), "the graceful stop of the leaving silo");
        var health = await Guarded.For(silos.GrainOn(silos.Staying, id).Health(), "the health on the remaining silo");

        health.Status.Should().Be(InstanceHealthStatus.Unknown);
        silos.Staying.Rig.Host.InstanceIds.Should().NotContain(id);
        silos.Pulls.Should().NotContain(pull => pull.Silo == InstanceMoveSilos.Target);
    }

    [Fact]
    public async Task An_instance_that_was_never_started_arrives_idle_on_the_remaining_silo()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var id = Guid.NewGuid();
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => silos.GrainOn(silos.Leaving, id).Health()), "the activation on the leaving silo");

        await Guarded.For(silos.Leaving.StopGracefullyAsync(), "the graceful stop of the leaving silo");
        var health = await Guarded.For(silos.GrainOn(silos.Staying, id).Health(), "the health on the remaining silo");

        health.Status.Should().Be(InstanceHealthStatus.Unknown);
        silos.Staying.Rig.Host.InstanceIds.Should().NotContain(id);
        silos.Pulls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_that_fails_on_the_remaining_silo_leaves_the_instance_idle_and_is_not_tried_again()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        silos.RefuseSpecsOn(InstanceMoveSilos.Target);
        var id = Guid.NewGuid();
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => silos.GrainOn(silos.Leaving, id).Start(Build, 7)), "the start on the leaving silo");

        await Guarded.For(silos.Leaving.StopGracefullyAsync(), "the graceful stop of the leaving silo");
        await Guarded.For(silos.WhenPulledAsync(InstanceMoveSilos.Target, id), "the spec pull of the start on the remaining silo");
        var health = await Guarded.For(silos.GrainOn(silos.Staying, id).Health(), "the health on the remaining silo");

        health.Status.Should().Be(InstanceHealthStatus.Unknown);
        silos.Staying.Rig.Host.InstanceIds.Should().NotContain(id);
        silos.Pulls.Where(pull => pull.Silo == InstanceMoveSilos.Target).Should().ContainSingle();
    }

    [Fact]
    public async Task The_stop_of_the_leaving_silo_does_not_wait_for_the_plugin_start_on_the_remaining_silo()
    {
        await using var silos = await InstanceMoveSilos.StartAsync(unboundedStop: true);
        var id = Guid.NewGuid();
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => silos.GrainOn(silos.Leaving, id).Start(Build, 7)), "the start on the leaving silo");
        silos.HoldSpecsOn(InstanceMoveSilos.Target);

        await Guarded.For(silos.Leaving.StopGracefullyAsync(), "the graceful stop of the leaving silo while the start is held");
        await Guarded.For(silos.WhenPulledAsync(InstanceMoveSilos.Target, id), "the held spec pull of the start on the remaining silo");
        silos.ReleaseSpecsOn(InstanceMoveSilos.Target);
        await Guarded.For(silos.Probe.WaitForLineAsync(InstanceMoveSilos.RestoredDrain), "the restore of the drain once the start is released");
        var health = await Guarded.For(silos.GrainOn(silos.Staying, id).Health(), "the health on the remaining silo");

        health.Status.Should().Be(InstanceHealthStatus.Healthy);
    }

    [Fact]
    public async Task An_arrived_running_instance_survives_a_forced_collection_of_idle_activations_on_the_remaining_silo()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var id = Guid.NewGuid();
        await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => silos.GrainOn(silos.Leaving, id).Start(Build, 7)), "the start on the leaving silo");
        await Guarded.For(silos.Leaving.StopGracefullyAsync(), "the graceful stop of the leaving silo");
        await Guarded.For(silos.Probe.WaitForLineAsync(InstanceMoveSilos.RestoredDrain), "the restore of the drain on the remaining silo");

        await Guarded.For(silos.Staying.Grains.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero), "the forced collection of idle activations");
        var health = await Guarded.For(silos.GrainOn(silos.Staying, id).Health(), "the health on the remaining silo");

        health.Status.Should().Be(InstanceHealthStatus.Healthy);
        silos.Probe.Lines().Count(line => line == "starting").Should().Be(2);
        silos.Probe.Lines().Count(line => line == "stopping").Should().Be(1);
        silos.Pulls.Where(pull => pull.Silo == InstanceMoveSilos.Target && pull.InstanceId == id).Should().ContainSingle();
    }
}
