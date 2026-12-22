#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowRunMeteringTests : IAsyncLifetime
{
    private const string Probe = ProbeLeafBlock.TypeId;

    private static readonly (string, string)[] TwoProbes = [("a", Probe), ("b", Probe)];

    private static readonly (string, string)[] AroundAWait = [("a", Probe), ("w", WaitBlock.DefaultTypeId), ("b", Probe)];

    private WorkflowRunWorld world = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (world is not null)
        {
            await world.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_run_handed_to_another_silo_is_counted_there_and_finishes_once()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes);
        var first = world.Board.HoldFirst("a", honorsCancellation: true);
        var second = world.Board.HoldFirst("b", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var fenced = await first.Entered.WaitAsync(WorkflowRunWorld.Generous);
        world.Meter.Executing.Should().Be(1);
        world.Meter.ExecutingOn(fenced).Should().Be(1);

        world.EligibilityOf(fenced).Fence();
        first.Release();
        var taker = await second.Entered.WaitAsync(WorkflowRunWorld.Generous);

        taker.Should().NotBe(fenced);
        await UntilAsync(() => world.Meter.ExecutingOn(fenced) == 0, "the silo that handed the run over still counts it");
        world.Meter.ExecutingOn(taker).Should().Be(1);
        world.Meter.Executing.Should().Be(1);
        second.Release();
        await world.FinishedAsync(id);
        await UntilAsync(() => world.Meter.Finished.Count == 1 && world.Meter.Executing == 0, "the finished run is still counted");
        world.Meter.Finished.Should().ContainSingle().Which.Status.Should().Be(WorkflowRunStatusLabels.Succeeded);
    }

    [Fact]
    public async Task A_parked_run_is_not_counted_and_is_counted_again_when_it_goes_on()
    {
        world = await WorkflowRunWorld.StartAsync(1, AroundAWait);
        world.Waits.Trigger("w", ["k"]);
        var silo = world.Cluster.Silos[0].Name;
        var after = world.Board.HoldFirst("b", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.ParkedAsync(id);
        await UntilAsync(() => world.Meter.Executing == 0, "the parked run is counted");
        world.Meter.RaisedOn(silo).Should().Be(1);
        world.Clock.Advance(TimeSpan.FromHours(2));

        await world.Grain(world.Cluster.Silos[0], id).Deliver(
            new WorkflowRunDelivery("k", (await world.RowAsync(id)).WaitSequence, null, null));
        await after.Entered.WaitAsync(WorkflowRunWorld.Generous);

        world.Meter.Executing.Should().Be(1);
        world.Meter.RaisedOn(silo).Should().Be(2);
        after.Release();
        await world.FinishedAsync(id);
        await UntilAsync(() => world.Meter.Finished.Count == 1 && world.Meter.Executing == 0, "the finished run is still counted");
        world.Meter.Finished[0].Seconds.Should().BeGreaterThanOrEqualTo(TimeSpan.FromHours(2).TotalSeconds);
    }

    [Fact]
    public async Task A_run_lost_to_another_writer_is_not_left_counted()
    {
        world = await WorkflowRunWorld.StartAsync(1, TwoProbes);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var silo = world.Cluster.Silos[0].Name;
        world.Meter.ExecutingOn(silo).Should().Be(1);
        await world.MoveOnAsAnotherWriterAsync(id, "k");

        hold.Release();

        await UntilAsync(() => world.Meter.ExecutingOn(silo) == 0, "the run lost to another writer is counted");
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Meter.Finished.Should().ContainSingle().Which.Silo.Should().Be("writer");
    }

    [Fact]
    public async Task A_run_ended_by_name_at_its_activation_is_counted_as_finished_once()
    {
        world = await WorkflowRunWorld.StartAsync(1, AroundAWait);
        world.Waits.Trigger("w", ["k"]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.ParkedAsync(id);
        world.ProgramFault = new RunImageException(RunImageRules.ProgramMismatch, "the program changed");
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        await world.Grain(world.Cluster.Silos[0], id).Run();

        await world.FinishedAsync(id);
        await UntilAsync(() => world.Meter.Finished.Count > 0, "the end was not counted");
        world.Meter.Finished.Should().ContainSingle().Which.Status.Should().Be(WorkflowRunStatusLabels.Failed);
        world.Meter.Executing.Should().Be(0);
    }

    private static Task UntilAsync(Func<bool> reached, string failure) =>
        Spin.UntilAsync(() => Task.FromResult(reached()), WorkflowRunWorld.Generous, failure);
}
