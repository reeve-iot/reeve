#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Starts;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;
using ScriptStartAnswer = Reeve.Infrastructure.Automations.WorkflowStartAnswer;

namespace Reeve.Infrastructure.IntegrationTests.Workflows.Starts;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowCallsTests : IAsyncDisposable
{
    private const string Probe = ProbeLeafBlock.TypeId;

    private static readonly (string, string)[] OneProbe = [("a", Probe)];

    private static readonly (string, string)[] OneWait = [("w", WaitBlock.DefaultTypeId)];

    private static readonly (string, string)[] Calling = [("c", "SubWorkflow")];

    private WorkflowRunWorld world = null!;

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_completed_run_answers_its_typed_outputs_and_a_later_wait_answers_at_once()
    {
        await StartWorldAsync(OneProbe);
        await world.RewriteDefinitionAsync(world.WorkflowId, MachineGraphs.Chain(
            new GraphStep("a", Probe),
            new GraphStep("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)
            {
                Literals = new Dictionary<string, object?> { ["Number"] = 7, ["Greeting"] = "hello" },
            }),
            """[{"name":"Number","type":"Number"},{"name":"Greeting","type":"String"}]""");

        var result = await CallAsync();

        var completed = result.Should().BeOfType<WorkflowCallResult.Completed>().Which;
        completed.Outputs.Should().BeEquivalentTo(new Dictionary<string, object?> { ["Number"] = 7, ["Greeting"] = "hello" });
        (await world.Grain(world.Cluster.Silos[1], completed.ExecutionId).Settled(CancellationToken.None))
            .Should().Be(WorkflowRunSettling.Finished);
    }

    [Fact]
    public async Task A_call_waits_through_a_sleep()
    {
        await StartWorldAsync(OneWait);
        world.Waits.Until("w", world.Clock, TimeSpan.FromHours(1));
        var call = CallAsync();
        var id = await OnlyRunAsync();
        await world.ParkedAsync(id);

        world.Clock.Advance(TimeSpan.FromHours(2));

        (await call.WaitAsync(WorkflowRunWorld.Generous)).Should().BeOfType<WorkflowCallResult.Completed>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_parked_until_something_happens_answers_parked(bool recheck)
    {
        await StartWorldAsync(recheck ? [("w", CheckedWaitBlock.FlagAndNumber)] : OneWait);
        if (!recheck)
        {
            world.Waits.Trigger("w", ["k"]);
        }

        var result = await CallAsync();

        result.Should().BeOfType<WorkflowCallResult.Parked>();
    }

    [Fact]
    public async Task A_queued_run_waits_for_its_place_and_completes()
    {
        await StartWorldAsync(OneProbe);
        await world.ConfigureWorkflowAsync(world.WorkflowId, WorkflowMode.Queued, maxConcurrentRuns: 1);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var first = CallAsync();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var second = CallAsync();
        var queued = await RunInStateAsync(MachineRunState.Queued);
        var placed = world.Cluster.Silos[1].Grains.GetGrain<IWorkflowGrain>(world.WorkflowId)
            .Placed(queued, CancellationToken.None);

        hold.Release();

        (await placed.WaitAsync(WorkflowRunWorld.Generous)).Should().Be(new WorkflowStartAnswer.Started());
        (await first.WaitAsync(WorkflowRunWorld.Generous)).Should().BeOfType<WorkflowCallResult.Completed>();
        (await second.WaitAsync(WorkflowRunWorld.Generous)).Should().BeOfType<WorkflowCallResult.Completed>()
            .Which.ExecutionId.Should().Be(queued);
    }

    [Fact]
    public async Task A_pending_restart_that_stands_aside_for_a_newer_one_is_not_started()
    {
        await StartWorldAsync(OneProbe);
        await world.ConfigureWorkflowAsync(world.WorkflowId, WorkflowMode.Restart, maxConcurrentRuns: 1);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        _ = CallAsync();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var second = CallAsync();
        await RunInStateAsync(MachineRunState.RestartPending);

        var third = CallAsync();

        (await second.WaitAsync(WorkflowRunWorld.Generous)).Should().BeOfType<WorkflowCallResult.NotStarted>()
            .Which.Outcome.Should().Be("skipped");
        hold.Release();
        (await third.WaitAsync(WorkflowRunWorld.Generous)).Should().BeOfType<WorkflowCallResult.Completed>();
    }

    [Fact]
    public async Task A_run_cancelled_while_it_is_queued_answers_cancelled()
    {
        await StartWorldAsync(OneProbe);
        await world.ConfigureWorkflowAsync(world.WorkflowId, WorkflowMode.Queued, maxConcurrentRuns: 1);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        _ = CallAsync();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var second = CallAsync();
        var queued = await RunInStateAsync(MachineRunState.Queued);

        await CancelAsync(world.WorkflowId, queued);

        (await second.WaitAsync(WorkflowRunWorld.Generous)).Should().Be(new WorkflowCallResult.Cancelled(queued));
    }

    [Fact]
    public async Task A_run_whose_leaf_fails_answers_its_failure()
    {
        await StartWorldAsync(OneProbe);
        world.Board.Fail("a");

        var result = await CallAsync();

        var failure = result.Should().BeOfType<WorkflowCallResult.Failed>().Which.Failure;
        failure.NodeId.Should().Be("a");
        failure.BlockTypeId.Should().Be(Probe);
        failure.Message.Should().Contain("the probe failed");
    }

    [Fact]
    public async Task A_run_that_passes_its_timeout_answers_timed_out()
    {
        await StartWorldAsync(OneProbe);
        await world.ConfigureWorkflowAsync(world.WorkflowId, executionTimeoutSeconds: 1);
        world.Board.HoldFirst("a", honorsCancellation: true);

        var result = await CallAsync();

        result.Should().BeOfType<WorkflowCallResult.TimedOut>().Which.TimeoutSeconds.Should().Be(1);
    }

    [Fact]
    public async Task A_run_cancelled_during_a_leaf_answers_cancelled()
    {
        await StartWorldAsync(OneProbe);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var call = CallAsync();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var id = await OnlyRunAsync();

        await CancelAsync(world.WorkflowId, id);

        (await call.WaitAsync(WorkflowRunWorld.Generous)).Should().Be(new WorkflowCallResult.Cancelled(id));
    }

    [Fact]
    public async Task A_run_whose_silo_is_killed_during_a_leaf_is_answered_as_lost_and_still_finishes()
    {
        await StartWorldAsync(OneProbe);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var call = CallOnOtherSiloAsync();
        var victim = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));
        var rerun = world.Board.HoldFirst("a", honorsCancellation: false);
        var id = await OnlyRunAsync();

        await world.Cluster.KillAsync(victim);

        var lost = (await call.Awaiting(running => running.WaitAsync(WorkflowRunWorld.Generous))
            .Should().ThrowAsync<WorkflowOutcomeLostException>()).Which;
        lost.WorkflowId.Should().Be(world.WorkflowId);
        lost.ExecutionId.Should().Be(id);
        rerun.Release();
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_silo_that_stops_while_the_run_sleeps_on_it_answers_the_caller_as_lost_and_the_run_still_finishes()
    {
        await StartWorldAsync(OneWait);
        world.Waits.Until("w", world.Clock, TimeSpan.FromHours(1));
        var call = CallOnOtherSiloAsync();
        var id = await OnlyRunAsync();
        await world.ParkedAsync(id);
        await world.Arrivals.OfAsync(id);

        await world.Cluster.StopAsync(world.Cluster.Silos[1]).WaitAsync(WorkflowRunWorld.Generous);

        await LostAsync(call, id);
        (await FinishedWithTimePassingAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_silo_that_stops_during_a_leaf_that_cancels_answers_the_caller_as_lost_and_the_run_finishes_elsewhere()
    {
        await StartWorldAsync(OneProbe);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var call = CallOnOtherSiloAsync();
        var victim = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));
        var rerun = world.Board.HoldFirst("a", honorsCancellation: false);
        var id = await OnlyRunAsync();
        await world.Arrivals.OfAsync(id);

        await world.Cluster.StopAsync(victim).WaitAsync(WorkflowRunWorld.Generous);

        await LostAsync(call, id);
        rerun.Release();
        (await FinishedWithTimePassingAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.Executions[^1].Silo.Should().NotBe(victim.Name);
    }

    [Fact]
    public async Task A_step_that_ends_within_the_grace_of_a_stopping_silo_answers_the_caller_with_its_outcome()
    {
        await StartWorldAsync(OneProbe, leafStopGrace: WorkflowRunWorld.Generous);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var call = CallOnOtherSiloAsync();
        var victim = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));
        await world.Arrivals.OfAsync(await OnlyRunAsync());
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var signal = victim.Services.GetRequiredService<WorkflowRunStop>().Began.Register(() => began.TrySetResult());
        var stop = world.Cluster.StopAsync(victim);
        await began.Task.WaitAsync(WorkflowRunWorld.Generous);

        hold.Release();

        (await call.WaitAsync(WorkflowRunWorld.Generous)).Should().BeOfType<WorkflowCallResult.Completed>();
        await stop.WaitAsync(WorkflowRunWorld.Generous);
    }

    [Fact]
    public async Task A_silo_that_stops_while_a_run_is_queued_on_it_answers_that_runs_caller_as_lost_and_both_runs_finish()
    {
        await StartWorldAsync(OneProbe, leafStopGrace: WorkflowRunWorld.Generous);
        await world.ConfigureWorkflowAsync(world.WorkflowId, WorkflowMode.Queued, maxConcurrentRuns: 1);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var first = CallOnOtherSiloAsync();
        var victim = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));
        var running = await OnlyRunAsync();
        await world.Arrivals.OfAsync(running);
        var second = CallOnOtherSiloAsync();
        var queued = await RunInStateAsync(MachineRunState.Queued);
        await world.Arrivals.OfAsync(queued);

        var stop = world.Cluster.StopAsync(victim);

        await LostAsync(second, queued);
        hold.Release();
        (await first.WaitAsync(WorkflowRunWorld.Generous)).Should().BeOfType<WorkflowCallResult.Completed>();
        await stop.WaitAsync(WorkflowRunWorld.Generous);
        (await FinishedWithTimePassingAsync(running)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await FinishedWithTimePassingAsync(queued)).Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_that_goes_away_ends_the_run_only_when_the_call_cancels_it(bool cancelsRun)
    {
        await StartWorldAsync(OneProbe);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        using var caller = new CancellationTokenSource();
        var call = CallAsync(cancelsRun, caller.Token);
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var id = await OnlyRunAsync();

        await caller.CancelAsync();

        await call.Awaiting(running => running.WaitAsync(WorkflowRunWorld.Generous))
            .Should().ThrowAsync<OperationCanceledException>();
        if (!cancelsRun)
        {
            (await world.RowAsync(id)).State.Should().Be(MachineRunState.Running);
            hold.Release();
        }

        (await world.FinishedAsync(id)).Outcome.Should()
            .Be(cancelsRun ? MachineRunOutcome.Cancelled : MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_cancel_of_a_parent_reaches_the_leaf_of_its_callee()
    {
        await StartWorldAsync(Calling, callee: OneProbe);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        var call = CallAsync();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var id = await OnlyRunAsync();

        await CancelAsync(world.WorkflowId, id);

        (await call.WaitAsync(WorkflowRunWorld.Generous)).Should().Be(new WorkflowCallResult.Cancelled(id));
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
    }

    [Fact]
    public async Task A_run_a_script_started_carries_its_start_chain_and_outlives_a_cancel_of_the_parent()
    {
        await StartWorldAsync(OneProbe, callee: [("b", Probe)]);
        var parentHold = world.Board.HoldFirst("a", honorsCancellation: true);
        var childHold = world.Board.HoldFirst("b", honorsCancellation: false);
        var parent = CallAsync();
        await parentHold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var parentId = await OnlyRunAsync();
        var starter = new FrontDoorScriptStarter(Calls(world.Cluster.Silos[0]));
        var script = starter.StartAsync(
            new ScriptWorkflowStart(world.CalleeId, null, parentId, [world.WorkflowId, world.CalleeId]),
            NullLogger.Instance,
            CancellationToken.None);
        await childHold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var childId = (await world.RunIdsAsync(world.CalleeId)).Single();

        await CancelAsync(world.WorkflowId, parentId);

        (await parent.WaitAsync(WorkflowRunWorld.Generous)).Should().Be(new WorkflowCallResult.Cancelled(parentId));
        (await world.RowAsync(childId)).State.Should().Be(MachineRunState.Running);
        (await world.ImageAsync(childId)).StartChain.Should().Equal(world.WorkflowId, world.CalleeId);
        childHold.Release();
        (await script.WaitAsync(WorkflowRunWorld.Generous)).Should().BeOfType<ScriptStartAnswer.Returned>();
    }

    private async Task LostAsync(Task<WorkflowCallResult> call, Guid executionId)
    {
        var lost = (await call.Awaiting(waiting => waiting.WaitAsync(WorkflowRunWorld.Generous))
            .Should().ThrowAsync<WorkflowOutcomeLostException>()).Which;
        lost.WorkflowId.Should().Be(world.WorkflowId);
        lost.ExecutionId.Should().Be(executionId);
    }

    private Task<MachineRunRow> FinishedWithTimePassingAsync(Guid id) =>
        world.UntilAsync(
            id,
            row =>
            {
                world.Clock.Advance(TimeSpan.FromMinutes(10));
                return row.State == MachineRunState.Finished;
            },
            "the run did not finish");

    private async Task StartWorldAsync(
        (string, string)[] nodes, (string, string)[]? callee = null, TimeSpan? leafStopGrace = null)
    {
        var settings = new WorkflowRunWorldSettings { StoredPrograms = true, RealWorkflowGrain = true, Callee = callee };
        world = await WorkflowRunWorld.StartAsync(
            2, nodes, settings with { LeafStopGrace = leafStopGrace ?? settings.LeafStopGrace });
        world.Permissions.Shared = true;
    }

    private IWorkflowCalls Calls(ClusterSilo silo) => world.FrontDoorServices(silo).GetRequiredService<IWorkflowCalls>();

    private Task<WorkflowCallResult> CallAsync(bool cancelsRun = false, CancellationToken cancellationToken = default) =>
        Calls(world.Cluster.Silos[0]).CallAsync(
            new WorkflowCall(new WorkflowStartCommand(world.WorkflowId)) { CancelsRun = cancelsRun }, cancellationToken);

    private Task<WorkflowCallResult> CallOnOtherSiloAsync()
    {
        var calls = Calls(world.Cluster.Silos[0]);
        RequestContext.Set(IPlacementDirector.PlacementHintKey, world.Cluster.Silos[1].Address);
        try
        {
            return calls.CallAsync(
                new WorkflowCall(new WorkflowStartCommand(world.WorkflowId)), CancellationToken.None);
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    private Task CancelAsync(Guid workflowId, Guid executionId) =>
        world.Cluster.Silos[0].Grains.GetGrain<IWorkflowGrain>(workflowId).Cancel(executionId);

    private async Task<Guid> OnlyRunAsync()
    {
        await Reeve.Infrastructure.Tests.Plugins.Spin.UntilAsync(
            async () => (await world.RunIdsAsync(world.WorkflowId)).Count == 1,
            WorkflowRunWorld.Generous,
            "no run was stored");
        return (await world.RunIdsAsync(world.WorkflowId)).Single();
    }

    private async Task<Guid> RunInStateAsync(MachineRunState state)
    {
        Guid? found = null;
        await Reeve.Infrastructure.Tests.Plugins.Spin.UntilAsync(
            async () =>
            {
                foreach (var id in await world.RunIdsAsync(world.WorkflowId))
                {
                    if ((await world.RowAsync(id)).State == state)
                    {
                        found = id;
                    }
                }

                return found is not null;
            },
            WorkflowRunWorld.Generous,
            $"no run is {state}");
        return found!.Value;
    }
}
