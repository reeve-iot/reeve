using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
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
    public async Task A_run_that_never_parked_and_whose_commit_throws_once_is_finished_by_the_hosts_own_timer()
    {
        var fault = new OneFailingCommit();
        world = await WorkflowRunWorld.StartAsync(1, TwoProbes, new WorkflowRunWorldSettings
        {
            Services = services => services.AddSingleton<IMachineRunStore>(provider =>
                new FailingCommitStore(new EfMachineRunStore(provider.GetRequiredService<IServiceScopeFactory>()), fault)),
        });
        var id = await world.AdmitAsync();

        await world.Grain(world.Cluster.Silos[0], id).Run();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Logs.Entries.Should().ContainSingle(entry => entry.Event.Name == "LogStepFailed" && entry.Message.Contains(id.ToString()));
    }

    [Fact]
    public async Task A_run_whose_silo_is_killed_during_a_leaf_is_finished_by_another_silo_and_records_each_step_once()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes, new WorkflowRunWorldSettings { RealWorkflowGrain = true });
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var id = await world.AdmitAsync();
        await world.Cluster.Silos[0].Grains.GetGrain<IWorkflowGrain>(world.WorkflowId).Reconcile();
        var victim = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));

        await world.Cluster.KillAsync(victim);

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

        await world.Cluster.StopAsync(stopping);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.CountOf("a").Should().Be(2);
        (await world.StepNodesAsync(id)).Should().Equal("a", "b");
    }

    [Fact]
    public async Task A_block_that_runs_while_the_host_stops_finishes_and_is_saved_before_anything_is_stopped()
    {
        var witness = new StopWitness();
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes, new WorkflowRunWorldSettings
        {
            RetryInterval = TimeSpan.FromHours(1),
            LeafStopGrace = TimeSpan.FromHours(1),
            DrainsBeforeStop = true,
            HostedWitness = () => witness,
        });
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var stopping = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));
        witness.Look = async () => (hold.IsReleased, await world.StepNodesAsync(id));

        var stop = world.Cluster.StopAsync(stopping);
        hold.Release();
        await stop;

        witness.Seen.Should().NotBeEmpty();
        witness.Seen.Should().OnlyContain(seen => seen.Released && seen.Steps.Contains("a"));
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.CountOf("a").Should().Be(1);
        world.Board.Executions.Single(execution => execution.Node == "b").Silo.Should().NotBe(stopping.Name);
        (await world.StepNodesAsync(id)).Should().Equal("a", "b");
    }

    [Fact]
    public async Task A_block_that_outlives_the_grace_of_a_stopping_host_runs_on_another_silo_before_anything_is_stopped()
    {
        var witness = new StopWitness();
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes, new WorkflowRunWorldSettings
        {
            RetryInterval = TimeSpan.FromHours(1),
            DrainsBeforeStop = true,
            HostedWitness = () => witness,
        });
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var stopping = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));
        witness.Look = async () =>
        {
            await world.FinishedAsync(id);
            return (hold.IsReleased, await world.StepNodesAsync(id));
        };

        await world.Cluster.StopAsync(stopping);

        witness.Seen.Should().ContainSingle().Which.Steps.Should().Equal("a", "b");
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        hold.IsReleased.Should().BeFalse();
        world.Board.CountOf("a").Should().Be(2);
        world.Board.Executions.Last(execution => execution.Node == "a").Silo.Should().NotBe(stopping.Name);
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
        world.Waits.Trigger("w", ["k"], TimeSpan.FromHours(1));
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.ParkedAsync(id);
        await world.ReminderStoredAsync(WorkflowRunSchedule.WakeReminder);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        world.Clock.Advance(TimeSpan.FromHours(2));

        await world.Grain(world.Cluster.Silos[1], id).AsReference<IRemindable>().ReceiveReminder(WorkflowRunSchedule.WakeReminder, default);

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
    public async Task A_run_of_a_stopping_replica_moves_and_the_stopping_one_starts_no_further_leaf()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var stopping = await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        world.AnnounceStop(stopping);
        hold.Release();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.Executions.Should().HaveCount(2);
        world.Board.Executions[1].Silo.Should().NotBe(stopping);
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
        var detail = await world.Executions().FindAsync(id, CancellationToken.None);
        detail!.Status.Should().Be(WorkflowExecutionStateStatus.Failed);
        detail.FailureReason.Should().Contain("has been unavailable");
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
    public async Task A_cancel_that_meets_a_failed_activation_ends_the_run_once_the_activation_works_again()
    {
        world = await WorkflowRunWorld.StartAsync(1, TwoProbes, new WorkflowRunWorldSettings { RealWorkflowGrain = true });
        var id = await world.AdmitAsync();
        world.ProgramFault = new WorkflowBlocksNotRegisteredYetException(
            world.WorkflowId, world.VersionOf(world.WorkflowId), "The block is not registered.");
        var answer = await world.Cluster.Silos[0].Grains.GetGrain<IWorkflowGrain>(world.WorkflowId).Cancel(id);
        await world.ProgramFaultThrown.Task.WaitAsync(WorkflowRunWorld.Generous);

        world.ProgramFault = null;

        answer.Should().Be(WorkflowCancelAnswer.ForwardedToRun);
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        world.Board.CountOf("a").Should().Be(0);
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
    public async Task A_parked_run_given_a_delivery_while_every_silo_is_stopping_waits_and_finishes_on_a_silo_that_serves_again()
    {
        world = await WorkflowRunWorld.StartAsync(2, AroundAWait, new WorkflowRunWorldSettings { RetryInterval = TimeSpan.FromHours(1) });
        world.Waits.Trigger("w", ["k"]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var parked = await world.ParkedAsync(id);
        world.AnnounceStopOfAll();

        await world.Grain(world.Cluster.Silos[0], id).Deliver(new WorkflowRunDelivery("k", parked.WaitSequence, null, null));
        await world.LoadedAsync(id, 2);
        var settled = world.LoadsOf(id);
        await world.RunOthersAsync(5);

        world.LoadsOf(id).Should().Be(settled);
        world.TakeBackStopOfAll();
        await world.Grain(world.Cluster.Silos[0], id).AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(id)).Should().Equal("a", "w", "b");
    }

    [Fact]
    public async Task A_run_activated_on_an_ineligible_host_does_not_step_until_a_cancel_pulls_the_step_forward()
    {
        world = await WorkflowRunWorld.StartAsync(2, TwoProbes, new WorkflowRunWorldSettings { RetryInterval = TimeSpan.FromHours(1) });
        world.AnnounceStopOfAll();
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
    public async Task A_stopping_silo_hands_a_delivery_with_its_data_and_variables_to_another_one(string waitBlock, object item, string applied)
    {
        world = await WorkflowRunWorld.StartAsync(2, [("w", waitBlock), ("b", Probe)]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var parked = await world.ParkedAsync(id);
        var holder = world.Board.Executions.Single(execution => execution.Node == "w").Silo;
        world.AnnounceStop(holder);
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

        var stop = world.Cluster.StopAsync(stopping);
        await world.CancelSignalledStop();
        hold.Release();
        await stop;

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        world.Board.CountOf("b").Should().Be(0);
    }

    [Fact]
    public async Task A_delivery_whose_check_is_not_satisfied_leaves_the_run_parked_with_no_scope_open()
    {
        world = await WorkflowRunWorld.StartAsync(1, [("w", CheckedWaitBlock.FlagAndNumber), ("b", Probe)]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var parked = await world.ParkedAsync(id);
        await Spin.UntilAsync(() => Task.FromResult(world.Segments.Open == 0), WorkflowRunWorld.Generous, "the park kept a scope open");
        var opened = world.Segments.Opened;
        var variables = new Dictionary<string, object?> { ["item"] = false, ["value"] = 7 };

        await world.Grain(world.Cluster.Silos[0], id).Deliver(new WorkflowRunDelivery("k", parked.WaitSequence, null, variables));

        await Spin.UntilAsync(() => Task.FromResult(world.Segments.Opened > opened), WorkflowRunWorld.Generous, "the check did not run");
        await Spin.UntilAsync(() => Task.FromResult(world.Segments.Open == 0), WorkflowRunWorld.Generous, "the check kept a scope open");
        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Parked);
        world.Board.CountOf("b").Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Signals_the_kernel_refused_while_a_step_ran_reach_the_next_activation(bool hostStops)
    {
        var kernels = new HeldKernels();
        world = await WorkflowRunWorld.StartAsync(1, TwoProbes, new WorkflowRunWorldSettings { Kernels = kernels });
        var grain = world.Grain(world.Cluster.Silos[0], Guid.NewGuid());
        await grain.Run();
        var first = await kernels.NextAsync();
        await first.Stepping;

        await grain.Cancel();
        await grain.Deliver(new WorkflowRunDelivery("k", 3, null, null));
        first.Release(hostStops ? new MachineRunStep.Stopped([], false, false) : new MachineRunStep.Migrate([], false));

        var next = await kernels.NextAsync();
        await next.Cancelled;
        var delivery = await next.Delivered;
        delivery.Key.Should().Be("k");
        delivery.WaitSequence.Should().Be(3);
    }

    [Fact]
    public async Task A_cancel_lost_with_the_only_silo_is_warned_about_by_the_time_it_has_stopped()
    {
        world = await WorkflowRunWorld.StartAsync(1, TwoProbes, new WorkflowRunWorldSettings { RetryInterval = TimeSpan.FromHours(1) });
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var id = await world.AdmitAsync();
        var only = world.Cluster.Silos[0];
        await world.Grain(only, id).Run();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        await world.Grain(only, id).Cancel();

        await StopDuringLeafAsync(only, hold);

        LossWarningsOf(id).Should().ContainSingle();
    }

    [Fact]
    public async Task A_delivery_queued_on_the_only_silo_is_handed_back_to_it_until_it_stops_and_then_warned_about()
    {
        world = await WorkflowRunWorld.StartAsync(1, AroundAWait, new WorkflowRunWorldSettings { RetryInterval = TimeSpan.FromHours(1) });
        world.Waits.Trigger("w", ["k"]);
        var id = await world.AdmitAsync();
        var only = world.Cluster.Silos[0];
        await world.Grain(only, id).Run();
        var parked = await world.ParkedAsync(id);
        world.AnnounceStopOfAll();
        await world.Grain(only, id).Deliver(new WorkflowRunDelivery("k", parked.WaitSequence, null, null));
        await world.LoadedAsync(id, 2);
        await world.RunOthersAsync(1);
        LossWarningsOf(id).Should().BeEmpty();

        await world.Cluster.StopAsync(only);

        LossWarningsOf(id).Should().ContainSingle();
    }

    [Fact]
    public async Task A_stop_of_the_only_silo_with_nothing_queued_warns_of_no_loss()
    {
        world = await WorkflowRunWorld.StartAsync(1, TwoProbes, new WorkflowRunWorldSettings { RetryInterval = TimeSpan.FromHours(1) });
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var id = await world.AdmitAsync();
        var only = world.Cluster.Silos[0];
        await world.Grain(only, id).Run();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        await StopDuringLeafAsync(only, hold);

        world.Logs.Entries
            .Where(entry => entry.Event.Name is "LogHandBackLost" or "LogCallFailed" or "LogCallsLost" && entry.Message.Contains(id.ToString()))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task The_canceller_ends_a_parked_and_a_running_machine_run_through_the_workflow_grain_and_refuses_a_finished_one()
    {
        world = await WorkflowRunWorld.StartAsync(1, AroundAWait, new WorkflowRunWorldSettings { RealWorkflowGrain = true });
        world.Waits.Trigger("w", ["k"]);
        var only = world.Cluster.Silos[0];
        var parked = await world.AdmitAsync();
        await world.Grain(only, parked).Run();
        await world.ParkedAsync(parked);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var running = await world.AdmitAsync();
        await world.Grain(only, running).Run();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var canceller = world.Canceller(only);

        var parkedResult = await canceller.CancelAsync(parked, world.WorkflowId, CancellationToken.None);
        var runningResult = await canceller.CancelAsync(running, null, CancellationToken.None);
        (await world.FinishedAsync(parked)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        (await world.FinishedAsync(running)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        var again = await canceller.CancelAsync(parked, null, CancellationToken.None);
        var unknown = await canceller.CancelAsync(Guid.NewGuid(), null, CancellationToken.None);
        var ofAnotherWorkflow = await canceller.CancelAsync(parked, Guid.NewGuid(), CancellationToken.None);

        parkedResult.Outcome.Should().Be(WorkflowRunCancelOutcome.Cancelled);
        runningResult.Outcome.Should().Be(WorkflowRunCancelOutcome.Cancelled);
        again.Should().Be(new WorkflowRunCancelResult(WorkflowRunCancelOutcome.AlreadyEnded, WorkflowExecutionStateStatus.Cancelled));
        unknown.Outcome.Should().Be(WorkflowRunCancelOutcome.NotFound);
        ofAnotherWorkflow.Outcome.Should().Be(WorkflowRunCancelOutcome.NotFound);
        await world.Live.ToldAsync(6, WorkflowRunWorld.Generous);
        world.Live.Told.Where(told => told.ExecutionId == parked).Select(told => told.Said).Should().Equal(
            "started a", "completed a", "started w", "failed w");
        world.Live.Told.Where(told => told.ExecutionId == running).Select(told => told.Said).Should().Equal("started a", "failed a");
    }

    [Fact]
    public async Task The_live_view_is_told_of_the_root_blocks_and_the_call_and_of_no_block_of_a_called_workflow()
    {
        world = await WorkflowRunWorld.StartAsync(
            1, [("a", Probe), ("call", "SubWorkflow"), ("b", Probe)],
            new WorkflowRunWorldSettings
            {
                StoredPrograms = true,
                Callee = [("inner", Probe), ("deeper", "SubWorkflow")],
                InnerCallee = [("inner", Probe)],
            });
        world.Permissions.Shared = true;
        var id = await world.AdmitAsync();

        await world.Grain(world.Cluster.Silos[0], id).Run();
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);

        await world.Live.ToldAsync(6, WorkflowRunWorld.Generous);
        world.Live.Told.Should().OnlyContain(told => told.WorkflowId == world.WorkflowId && told.ExecutionId == id);
        world.Live.Told.Select(told => told.Said).Should().Equal(
            "started a", "completed a", "started call", "completed call", "started b", "completed b");
    }

    [Fact]
    public async Task A_cancel_while_a_block_of_a_called_workflow_runs_closes_the_call_block_alone()
    {
        world = await WorkflowRunWorld.StartAsync(
            1, [("call", "SubWorkflow")], new WorkflowRunWorldSettings { StoredPrograms = true, Callee = [("inner", Probe)] });
        world.Permissions.Shared = true;
        var hold = world.Board.HoldFirst("inner", honorsCancellation: true);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        await world.Grain(world.Cluster.Silos[0], id).Cancel();
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);

        await world.Live.ToldAsync(2, WorkflowRunWorld.Generous);
        world.Live.Told.Select(told => (told.WorkflowId, told.Said)).Should().Equal(
            (world.WorkflowId, "started call"), (world.WorkflowId, "failed call"));
    }

    [Fact]
    public async Task The_detail_of_a_machine_run_says_where_it_stands_while_it_runs_waits_and_after_it_ended()
    {
        world = await WorkflowRunWorld.StartAsync(1, AroundAWait);
        world.Waits.Trigger("w", ["k"], TimeSpan.FromHours(1));
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var executions = world.Executions();
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        var running = (await executions.FindAsync(id, CancellationToken.None))!;
        var runningRow = await world.RowAsync(id);
        hold.Release();
        var parkedRow = await world.ParkedAsync(id);
        var parked = (await executions.FindAsync(id, CancellationToken.None))!;
        var waiting = (RunImageWaiting)(await world.ImageAsync(id)).Pending;
        await world.Grain(world.Cluster.Silos[0], id).Deliver(new WorkflowRunDelivery("k", parkedRow.WaitSequence, null, null));
        var finishedRow = await world.FinishedAsync(id);
        var finished = (await executions.FindAsync(id, CancellationToken.None))!;

        running.Status.Should().Be(WorkflowExecutionStateStatus.Running);
        running.CurrentBlockPath.Should().Be("a");
        running.WorkflowVersion.Should().Be(1);
        running.Version.Should().Be((int)runningRow.Revision);
        running.StartedAtUtc.Should().Be(runningRow.AdmittedAt);
        running.WaitUntilUtc.Should().BeNull();

        parked.Status.Should().Be(WorkflowExecutionStateStatus.Suspended);
        parked.CurrentBlockPath.Should().Be("w");
        parked.WaitForEventKey.Should().Be("k");
        parked.WaitUntilUtc.Should().Be(waiting.Since + TimeSpan.FromHours(1));
        parked.LastTransitionUtc.Should().Be(parkedRow.UpdatedAt);

        finished.Status.Should().Be(WorkflowExecutionStateStatus.Completed);
        finished.CompletedAtUtc.Should().Be(finishedRow.FinishedAt);
        finished.WaitUntilUtc.Should().BeNull();
        finished.WaitForEventKey.Should().BeNull();
        finished.FailureReason.Should().BeNull();
    }

    [Fact]
    public async Task A_live_view_that_throws_does_not_hold_the_run_up()
    {
        world = await WorkflowRunWorld.StartAsync(1, TwoProbes, new WorkflowRunWorldSettings { RetryInterval = TimeSpan.FromHours(1) });
        world.Live.Fault = new InvalidOperationException("hub gone");
        var id = await world.AdmitAsync();

        await world.Grain(world.Cluster.Silos[0], id).Run();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.CountOf("a").Should().Be(1);
        world.Board.CountOf("b").Should().Be(1);
    }

    private async Task StopDuringLeafAsync(ClusterSilo silo, LeafHold hold)
    {
        var stop = world.Cluster.StopAsync(silo);
        await world.CancelSignalledStop();
        hold.Release();
        await stop;
    }

    private sealed class StopWitness : IHostedService
    {
        public Func<Task<(bool Released, IReadOnlyList<string> Steps)>>? Look { get; set; }

        public ConcurrentQueue<(bool Released, IReadOnlyList<string> Steps)> Seen { get; } = new();

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (Look is { } look)
            {
                Seen.Enqueue(await look());
            }
        }
    }

    private IEnumerable<LoggedEntry> LossWarningsOf(Guid id) => world.Logs.Entries.Where(entry =>
        entry.Level == LogLevel.Warning && entry.Event.Name == "LogHandBackLost" && entry.Message.Contains(id.ToString()));

    private sealed class OneFailingCommit
    {
        private int thrown;

        public bool Take() => Interlocked.Exchange(ref thrown, 1) == 0;
    }

    private sealed class FailingCommitStore(IMachineRunStore inner, OneFailingCommit fault) : IMachineRunStore
    {
        public Task<MachineRunCommitResult> CommitAsync(MachineRunCommit commit, CancellationToken cancellationToken = default) =>
            fault.Take()
                ? Task.FromException<MachineRunCommitResult>(new TimeoutException("The store could not be reached."))
                : inner.CommitAsync(commit, cancellationToken);

        public Task AdmitAsync(MachineRunAdmission admission, CancellationToken cancellationToken = default) =>
            inner.AdmitAsync(admission, cancellationToken);

        public Task<MachineRunDecision> StartAsync(
            MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
            inner.StartAsync(admission, now, opening, cancellationToken);

        public Task<MachineRunDecision> StartAsync(
            MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, MachineWorkflowBook? book,
            CancellationToken cancellationToken) =>
            inner.StartAsync(admission, now, opening, book, cancellationToken);

        public Task<MachineRunDecision> DecideAsync(
            Guid executionId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
            inner.DecideAsync(executionId, now, opening, cancellationToken);

        public Task<MachineRunPromotion> PromoteAsync(
            Guid workflowId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
            inner.PromoteAsync(workflowId, now, opening, cancellationToken);

        public Task<MachineRunCancellation> CancelPendingAsync(Guid executionId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            inner.CancelPendingAsync(executionId, now, cancellationToken);

        public Task<MachineRunSnapshot?> FindAsync(Guid executionId, CancellationToken cancellationToken = default) =>
            inner.FindAsync(executionId, cancellationToken);

        public Task<IReadOnlyList<MachineRunRow>> ListUnfinishedAsync(Guid? workflowId, CancellationToken cancellationToken = default) =>
            inner.ListUnfinishedAsync(workflowId, cancellationToken);

        public Task<MachineRunPage> ListAsync(MachineRunQuery query, CancellationToken cancellationToken = default) =>
            inner.ListAsync(query, cancellationToken);

        public Task<IReadOnlyList<MachineRunPinned>> FindPinnedAsync(
            IReadOnlyCollection<Guid>? versionIds, IReadOnlyCollection<Guid>? workflowIds, CancellationToken cancellationToken = default) =>
            inner.FindPinnedAsync(versionIds, workflowIds, cancellationToken);

        public Task<IReadOnlyList<MachineRunWaiter>> FindWaitersAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
            inner.FindWaitersAsync(keys, cancellationToken);
    }
}
