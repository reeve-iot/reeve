#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Orleans.Core.Internal;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowRunGrainTests : IAsyncDisposable
{
    private const string Probe = ProbeLeafBlock.TypeId;

    private static readonly (string, string)[] TwoProbes = [("a", Probe), ("b", Probe)];

    private static readonly (string, string)[] AroundAWait = [("a", Probe), ("w", WaitBlock.DefaultTypeId), ("b", Probe)];

    private WorkflowRunWorld world = null!;

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_run_goes_to_its_end_with_its_history_frees_its_place_and_leaves_no_reminder()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes);
        var id = await world.AdmitAsync();

        await world.Grain(world.Cluster.Silos[0], id).Run();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.LogAsync(id)).Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        (await world.StepNodesAsync(id)).Should().Equal("a", "b");
        await world.PlaceToldAsync();
        await world.NoRemindersAsync();
    }

    [Fact]
    public async Task A_run_whose_silo_is_killed_during_a_leaf_is_finished_by_another_silo_and_records_each_step_once()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var victim = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));

        await world.Cluster.StopUngracefullyAsync(victim);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.CountOf("a").Should().Be(2);
        world.Board.Executions.Where(execution => execution.Node == "b").Should().ContainSingle().Which.Silo.Should().NotBe(victim.Name);
        (await world.StepNodesAsync(id)).Should().Equal("a", "b");
    }

    [Fact]
    public async Task A_silo_that_stops_gracefully_during_a_leaf_hands_the_run_to_another_one()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes, new WorkflowRunWorldSettings { RetryInterval = TimeSpan.FromHours(1) });
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var stopping = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));

        await world.Cluster.StopGracefullyAsync(stopping);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.CountOf("a").Should().Be(2);
        (await world.StepNodesAsync(id)).Should().Equal("a", "b");
    }

    [Fact]
    public async Task A_run_parked_on_a_trigger_holds_no_backstop_and_no_scope_and_a_delivery_on_another_silo_finishes_it()
    {
        world = await WorkflowRunWorld.StartAsync(2, AroundAWait);
        world.Waits.Trigger("w", ["k"]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var parked = await world.ParkedAsync(id);
        await world.NoRemindersAsync();
        await Spin.UntilAsync(() => Task.FromResult(world.Segments.Open == 0), WorkflowRunWorld.Generous, "the application scope stayed open");
        world.Segments.Opened.Should().BePositive();
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        await world.Grain(world.Cluster.Silos[1], id).Deliver(new WorkflowRunDelivery("k", parked.WaitSequence, null, null));

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(id)).Should().Equal("a", "w", "b");
    }

    [Fact]
    public async Task The_timeout_of_a_parked_run_fires_through_its_reminder_after_the_grain_was_deactivated()
    {
        world = await WorkflowRunWorld.StartAsync(2, AroundAWait);
        world.Waits.Trigger("w", ["k"], TimeSpan.FromSeconds(8));
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.ParkedAsync(id);
        (await world.Cluster.StoredReminderCountAsync(WorkflowRunSchedule.WakeReminder)).Should().Be(1);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(id)).Should().Equal("a", "w", "b");
        await world.NoRemindersAsync();
    }

    [Fact]
    public async Task A_cancel_reaches_the_running_leaf_and_ends_the_run_cancelled()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        await world.Grain(world.Cluster.Silos[1], id).Cancel();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        world.Board.CountOf("b").Should().Be(0);
        await world.PlaceToldAsync();
    }

    [Fact]
    public async Task A_run_of_a_fenced_replica_moves_and_the_fenced_one_starts_no_further_leaf()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var fenced = await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        world.EligibilityOf(fenced).Fence();
        hold.Release();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.Executions.Should().HaveCount(2);
        world.Board.Executions[1].Silo.Should().NotBe(fenced);
    }

    [Fact]
    public async Task A_block_that_stays_unavailable_ends_the_run_by_name_after_the_give_up()
    {
        world = await WorkflowRunWorld.StartAsync(1, [("a", Probe), ("l", ProbeLeafBlock.LateTypeId)]);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        world.RemoveLateBlock();
        hold.Release();

        var row = await world.UntilAsync(
            id,
            current =>
            {
                world.Clock.Advance(TimeSpan.FromMinutes(10));
                return current.State == MachineRunState.Finished;
            },
            "the run did not give up");

        row.Outcome.Should().Be(MachineRunOutcome.Failed);
        (await world.LogAsync(id)).ErrorMessage.Should().Contain("has been unavailable");
        world.Board.CountOf("l").Should().Be(0);
    }

    [Fact]
    public async Task A_block_that_comes_back_before_the_give_up_lets_the_run_go_on()
    {
        world = await WorkflowRunWorld.StartAsync(1, [("a", Probe), ("l", ProbeLeafBlock.LateTypeId)]);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        world.RemoveLateBlock();
        hold.Release();
        await Spin.UntilAsync(
            () => Task.FromResult(world.MissingBlocks.GetValueOrDefault(ProbeLeafBlock.LateTypeId) > 0),
            WorkflowRunWorld.Generous,
            "the missing block was not asked for");

        world.RestoreLateBlock();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.CountOf("l").Should().Be(1);
    }

    [Fact]
    public async Task A_run_sent_again_while_a_leaf_runs_starts_nothing()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.Grain(world.Cluster.Silos[1], id).Run();
        await world.Grain(world.Cluster.Silos[1], id).Deliver(new WorkflowRunDelivery("k", 0, null, null));
        world.Board.CountOf("a").Should().Be(1);
        hold.Release();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.Executions.Select(execution => execution.Node).Should().Equal("a", "b");
    }

    [Fact]
    public async Task A_granted_run_without_a_reminder_is_driven_when_a_silo_starts()
    {
        world = await WorkflowRunWorld.StartAsync(0, TwoProbes);
        var id = await world.AdmitAsync();
        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Running);

        await world.Cluster.AddSiloAsync();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_delivery_for_a_park_that_another_writer_made_while_the_grain_was_parked_is_not_lost()
    {
        world = await WorkflowRunWorld.StartAsync(1, [("w", WaitBlock.DefaultTypeId), ("x", WaitBlock.DefaultTypeId), ("b", Probe)]);
        world.Waits.Trigger("w", ["k"]).Trigger("x", ["m"]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var first = await world.ParkedAsync(id);
        var second = await world.MoveOnAsAnotherWriterAsync(id, "k");
        second.WaitSequence.Should().BeGreaterThan(first.WaitSequence);

        await world.Grain(world.Cluster.Silos[0], id).Deliver(new WorkflowRunDelivery("m", second.WaitSequence, null, null));

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(id)).Should().Equal("w", "x", "b");
    }

    [Fact]
    public async Task A_run_whose_program_no_longer_matches_its_image_ends_failed_by_name_and_frees_its_place()
    {
        world = await WorkflowRunWorld.StartAsync(1, AroundAWait);
        world.Waits.Until("w", world.Clock, TimeSpan.FromHours(1));
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.ParkedAsync(id);
        (await world.Cluster.StoredReminderCountAsync(WorkflowRunSchedule.BackstopReminder)).Should().Be(1);
        world.Places.Released.Should().BeEmpty();

        world.ProgramFault = new RunImageException(RunImageRules.ProgramMismatch, "the program changed");
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Failed);
        var log = await world.LogAsync(id);
        log.Status.Should().Be(WorkflowExecutionStatus.Failed);
        log.ErrorMessage.Should().Contain("the program changed");
        await world.PlaceToldAsync();
        await world.NoRemindersAsync();
    }

    [Fact]
    public async Task A_parked_run_given_a_delivery_while_every_silo_is_fenced_waits_and_finishes_after_readmission()
    {
        world = await WorkflowRunWorld.StartAsync(2, AroundAWait, new WorkflowRunWorldSettings { RetryInterval = TimeSpan.FromHours(1) });
        world.Waits.Trigger("w", ["k"]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var parked = await world.ParkedAsync(id);
        world.FenceAll();

        await world.Grain(world.Cluster.Silos[0], id).Deliver(new WorkflowRunDelivery("k", parked.WaitSequence, null, null));
        await world.LoadedAsync(id, 2);
        var settled = world.LoadsOf(id);
        await world.RunOthersAsync(5);

        world.LoadsOf(id).Should().Be(settled);
        world.ReadmitAll();
        await world.Grain(world.Cluster.Silos[0], id).AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(id)).Should().Equal("a", "w", "b");
    }

    [Fact]
    public async Task A_run_activated_on_an_ineligible_host_does_not_step_until_a_cancel_pulls_the_step_forward()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes, new WorkflowRunWorldSettings { RetryInterval = TimeSpan.FromHours(1) });
        world.FenceAll();
        var id = await world.AdmitAsync();

        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.LoadedAsync(id, 1);
        await world.RunOthersAsync(5);

        world.LoadsOf(id).Should().Be(1);
        await world.Grain(world.Cluster.Silos[1], id).Cancel();
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        world.Board.Executions.Should().BeEmpty();
    }

    [Theory]
    [InlineData(CheckedWaitBlock.FlagAndNumber, true, "\"item\":true,\"value\":7")]
    [InlineData(CheckedWaitBlock.TextAndNumber, "on", "\"item\":\"on\",\"value\":7")]
    [InlineData(CheckedWaitBlock.Unchecked, "on", "\"level\":3")]
    public async Task A_fenced_silo_hands_a_delivery_with_its_data_and_variables_to_another_one(string waitBlock, object item, string applied)
    {
        world = await WorkflowRunWorld.StartAsync(2, [("w", waitBlock), ("b", Probe)]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var parked = await world.ParkedAsync(id);
        var holder = world.Board.Executions.Single(execution => execution.Node == "w").Silo;
        world.EligibilityOf(holder).Fence();
        var variables = new Dictionary<string, object?> { ["item"] = item, ["value"] = 7 };

        await world.Grain(world.Cluster.Silos[0], id)
            .Deliver(new WorkflowRunDelivery("k", parked.WaitSequence, """{"level":3}""", variables));

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.Resumed.Should().ContainSingle().Which.Should().Contain(applied);
        world.Board.Executions.Single(execution => execution.Node == "b").Silo.Should().NotBe(holder);
    }

    [Fact]
    public async Task A_cancel_that_is_pending_when_a_silo_stops_is_handed_to_the_next_activation()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes, new WorkflowRunWorldSettings { RetryInterval = TimeSpan.FromHours(1) });
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var stopping = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));
        var other = world.Cluster.Silos.Single(silo => silo.Name != stopping.Name);
        await world.Grain(other, id).Cancel();
        world.Board.HoldFirst("a", honorsCancellation: true);

        var stop = world.Cluster.StopGracefullyAsync(stopping);
        await world.CancelSignalledStop();
        hold.Release();
        await stop;

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        world.Board.CountOf("b").Should().Be(0);
    }
}
