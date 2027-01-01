using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Workflows.Debugging;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Starts;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine.Testing;
using Xunit;
using IWorkflowDebugSessions = Reeve.Application.Workflows.IWorkflowDebugSessions;

namespace Reeve.Infrastructure.IntegrationTests.Workflows.Debugging;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowDebugRunTests : IAsyncDisposable
{
    private const string Probe = ProbeLeafBlock.TypeId;

    private static readonly (string, string)[] TwoProbes = [("a", Probe), ("b", Probe)];

    private static readonly (string, string)[] FourProbes = [("a", Probe), ("b", Probe), ("c", Probe), ("d", Probe)];

    private static readonly (string, string)[] AroundAWait = [("a", Probe), ("w", WaitBlock.DefaultTypeId), ("b", Probe)];

    private WorkflowRunWorld world = null!;

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_breakpoint_holds_before_the_block_runs_a_step_holds_at_the_next_one_and_a_resume_ends_the_run()
    {
        await StartWorldAsync(TwoProbes);
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "a");

        (await StartAsync(sessions, session)).Should().BeOfType<WorkflowDebugStart.Started>();

        await world.Debugger.NoticedAsync(session.Id, "Paused");
        world.Board.CountOf("a").Should().Be(0);
        var paused = await ViewAsync(sessions, session.Id);
        paused.Status.Should().Be("Paused");
        paused.CurrentPauseNodeId.Should().Be("a");
        paused.WorkflowExecutionLogId.Should().Be(session.Id);

        (await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Step)).Outcome
            .Should().Be(WorkflowDebugAnswerOutcome.Applied);
        await world.Debugger.NoticedAsync(session.Id, "Paused", 2);
        world.Board.CountOf("a").Should().Be(1);
        world.Board.CountOf("b").Should().Be(0);
        (await ViewAsync(sessions, session.Id)).CurrentPauseNodeId.Should().Be("b");

        (await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Resume)).Outcome
            .Should().Be(WorkflowDebugAnswerOutcome.Applied);
        var notices = await world.Debugger.NoticedAsync(session.Id, "Completed");

        notices.Select(notice => notice.Kind).Should().Equal(
            "Paused", "Resumed", "SnapshotCaptured", "Paused", "Resumed", "SnapshotCaptured", "Completed");
        notices[0].Payload.Should().Contain("\"nodeId\":\"a\"").And.Contain("\"debugSessionId\"");
        notices[2].Payload.Should().Contain("\"nodeId\":\"a\"").And.Contain("\"outputsJson\":{");
        notices[^1].Payload.Should().Be("Completed");
        var snapshots = await sessions.SnapshotsAsync(session.Id, CancellationToken.None);
        snapshots.Select(snapshot => snapshot.NodeId).Should().Equal("a", "b");
        snapshots[1].VariablesJson.Should().Contain("\"a\":");
        (await ViewAsync(sessions, session.Id)).Status.Should().Be("Completed");
        (await world.StepNodesAsync(session.Id)).Should().Equal("a", "b");
        world.Audits.Events.Select(audit => audit.Kind).Should().ContainInOrder(
            WorkflowAuditEventKinds.DebugSessionStarted, WorkflowAuditEventKinds.DebugBreakpointSet,
            WorkflowAuditEventKinds.DebugStep, WorkflowAuditEventKinds.DebugResumed);
        world.DebugMetrics.Received(1).RecordDebugSession(WorkflowDebugSessionOutcomes.Completed);
        world.DebugMetrics.Received(2).RecordDebugPauseDuration(Arg.Any<double>());
    }

    [Fact]
    public async Task A_resume_runs_to_the_next_breakpoint_and_breakpoints_set_while_the_run_runs_take_effect()
    {
        await StartWorldAsync(FourProbes);
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "a", "c");
        await StartAsync(sessions, session);
        await world.Debugger.NoticedAsync(session.Id, "Paused");

        await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Resume);
        await world.Debugger.NoticedAsync(session.Id, "Paused", 2);

        (await ViewAsync(sessions, session.Id)).CurrentPauseNodeId.Should().Be("c");
        world.Board.CountOf("b").Should().Be(1);
        var hold = world.Board.HoldFirst("c", honorsCancellation: false);
        await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Resume);
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        await sessions.SetBreakpointsAsync(session.Id, ["d"], CancellationToken.None);
        hold.Release();

        await world.Debugger.NoticedAsync(session.Id, "Paused", 3);
        (await ViewAsync(sessions, session.Id)).CurrentPauseNodeId.Should().Be("d");
        world.Board.CountOf("d").Should().Be(0);
    }

    [Fact]
    public async Task A_kill_while_paused_cancels_the_run_before_the_held_block_runs()
    {
        await StartWorldAsync(TwoProbes);
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "a");
        await StartAsync(sessions, session);
        await world.Debugger.NoticedAsync(session.Id, "Paused");

        (await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Kill)).Outcome
            .Should().Be(WorkflowDebugAnswerOutcome.Applied);

        await world.Debugger.NoticedAsync(session.Id, "Completed");
        (await world.FinishedAsync(session.Id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        (await ViewAsync(sessions, session.Id)).Status.Should().Be("Cancelled");
        world.Board.CountOf("a").Should().Be(0);
        world.DebugMetrics.Received(1).RecordDebugSession(WorkflowDebugSessionOutcomes.Killed);
        world.Audits.Events.Should().Contain(audit => audit.Kind == WorkflowAuditEventKinds.DebugKilled);
    }

    [Fact]
    public async Task A_kill_while_a_leaf_runs_cancels_it()
    {
        await StartWorldAsync(TwoProbes);
        var sessions = Sessions();
        var session = await CreateAsync(sessions);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);
        await StartAsync(sessions, session);
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Kill);

        (await world.FinishedAsync(session.Id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        await world.Debugger.NoticedAsync(session.Id, "Completed");
        world.Board.CountOf("b").Should().Be(0);
        (await ViewAsync(sessions, session.Id)).Status.Should().Be("Cancelled");
        world.DebugMetrics.Received(1).RecordDebugSession(WorkflowDebugSessionOutcomes.Killed);
    }

    [Fact]
    public async Task A_pause_nobody_answers_abandons_the_run_without_running_the_held_block()
    {
        await StartWorldAsync(TwoProbes);
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "a");
        await StartAsync(sessions, session);
        await world.Debugger.NoticedAsync(session.Id, "Paused");

        world.Clock.Advance(TimeSpan.FromSeconds(300));
        await WakeAsync(session.Id);

        (await world.FinishedAsync(session.Id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        await world.Debugger.NoticedAsync(session.Id, "Completed");
        world.Board.CountOf("a").Should().Be(0);
        (await ViewAsync(sessions, session.Id)).Status.Should().Be("Cancelled");
        world.DebugMetrics.Received(1).RecordDebugSession(WorkflowDebugSessionOutcomes.Abandoned);
    }

    [Fact]
    public async Task A_run_that_passes_its_timeout_during_a_pause_fails_the_session()
    {
        await StartWorldAsync(TwoProbes);
        await world.ConfigureWorkflowAsync(world.WorkflowId, executionTimeoutSeconds: 60);
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "a");
        await StartAsync(sessions, session);
        await world.Debugger.NoticedAsync(session.Id, "Paused");

        world.Clock.Advance(TimeSpan.FromSeconds(61));
        await WakeAsync(session.Id);

        (await world.Debugger.NoticedAsync(session.Id, "Completed"))[^1].Payload.Should().Be("Failed");
        world.Board.CountOf("a").Should().Be(0);
        (await ViewAsync(sessions, session.Id)).Status.Should().Be("Failed");
        world.DebugMetrics.Received(1).RecordDebugSession(WorkflowDebugSessionOutcomes.Failed);
    }

    [Fact]
    public async Task A_queued_debug_run_stays_bound_and_holds_at_its_breakpoint_once_it_has_its_place()
    {
        await StartWorldAsync(TwoProbes);
        await world.ConfigureWorkflowAsync(world.WorkflowId, WorkflowMode.Queued, maxConcurrentRuns: 1);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var first = await StartPlainRunAsync();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "a");

        (await StartAsync(sessions, session)).Should().BeOfType<WorkflowDebugStart.Started>();
        (await ViewAsync(sessions, session.Id)).Status.Should().Be("Bound");

        hold.Release();

        await world.Debugger.NoticedAsync(session.Id, "Paused");
        (await world.FinishedAsync(first)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await ViewAsync(sessions, session.Id)).CurrentPauseNodeId.Should().Be("a");
    }

    [Fact]
    public async Task A_debug_run_killed_while_queued_ends_cancelled()
    {
        await StartWorldAsync(TwoProbes);
        await world.ConfigureWorkflowAsync(world.WorkflowId, WorkflowMode.Queued, maxConcurrentRuns: 1);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        await StartPlainRunAsync();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "a");
        await StartAsync(sessions, session);

        (await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Kill)).Outcome
            .Should().Be(WorkflowDebugAnswerOutcome.Applied);

        (await ViewAsync(sessions, session.Id)).Status.Should().Be("Cancelled");
        (await world.FinishedAsync(session.Id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        hold.Release();
    }

    [Fact]
    public async Task A_session_deleted_before_its_run_is_stored_cancels_the_run_before_any_block()
    {
        await StartWorldAsync(TwoProbes);
        var frontDoor = world.FrontDoorServices(world.Cluster.Silos[0]);
        var deleting = new DeletingStarts(frontDoor.GetRequiredService<IWorkflowStarts>());
        var sessions = new MachineDebugSessions(
            frontDoor.GetRequiredService<IBackendCluster>(), deleting, frontDoor.GetRequiredService<IServiceScopeFactory>());
        var session = await CreateAsync(sessions, "a");
        deleting.Delete = () => sessions.DeleteAsync(session.Id, CancellationToken.None);

        await StartAsync(sessions, session);

        (await world.FinishedAsync(session.Id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        world.Board.Executions.Should().BeEmpty();
        (await sessions.FindAsync(session.Id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_run_whose_silo_dies_during_a_pause_finishes_without_its_debugger()
    {
        await StartWorldAsync(TwoProbes);
        var sessions = Sessions();
        var session = await On(world.Cluster.Silos[0], () => CreateAsync(sessions, "a"));
        await On(world.Cluster.Silos[1], () => StartAsync(sessions, session));
        await world.Debugger.NoticedAsync(session.Id, "Paused");
        var host = await world.HostOfAsync(session.Id);
        host.Should().Be(world.Cluster.Silos[1]);

        world.Debugger.DetachesAreLost = true;
        await world.Cluster.KillAsync(host);
        await WakeAsync(session.Id);
        (await world.FinishedAsync(session.Id)).Outcome.Should().Be(MachineRunOutcome.Completed);

        (await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Step)).Outcome
            .Should().Be(WorkflowDebugAnswerOutcome.NotHeld);
        (await ViewAsync(sessions, session.Id)).Status.Should().Be("Completed");
        world.Debugger.Of(session.Id).Select(notice => notice.Kind).Should().Equal("Paused", "Resumed", "Completed");
    }

    [Fact]
    public async Task A_run_whose_silo_stops_during_a_pause_tells_its_session_that_it_goes_on_without_it()
    {
        await StartWorldAsync(TwoProbes);
        var sessions = Sessions();
        var session = await On(world.Cluster.Silos[0], () => CreateAsync(sessions, "a"));
        await On(world.Cluster.Silos[1], () => StartAsync(sessions, session));
        await world.Debugger.NoticedAsync(session.Id, "Paused");

        await world.Cluster.StopAsync(await world.HostOfAsync(session.Id));

        await world.Debugger.NoticedAsync(session.Id, "Resumed");
        await WakeAsync(session.Id);
        (await world.FinishedAsync(session.Id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await ViewAsync(sessions, session.Id)).Status.Should().Be("Completed");
    }

    [Fact]
    public async Task A_run_that_attached_and_lost_its_session_is_not_cancelled_when_its_workflow_runs_it_again()
    {
        await StartWorldAsync(TwoProbes);
        var sessions = Sessions();
        await On(world.Cluster.Silos[0], ReconcileAsync);
        var session = await On(world.Cluster.Silos[1], () => CreateAsync(sessions, "a"));
        await On(world.Cluster.Silos[1], () => StartAsync(sessions, session));
        await world.Debugger.NoticedAsync(session.Id, "Paused");
        await world.Debugger.AttachReportedAsync(session.Id);
        var host = await world.HostOfAsync(session.Id);
        host.Should().Be(world.Cluster.Silos[1]);
        world.Debugger.DetachesAreLost = true;
        await world.Cluster.KillAsync(host);

        await ReconcileAsync();

        (await world.FinishedAsync(session.Id)).Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_later_attempt_whose_first_session_was_deleted_runs_when_its_workflow_runs_it_again()
    {
        await StartWorldAsync(TwoProbes);
        await RetryTwiceAsync(initialDelayMs: 60_000);
        world.Board.Fail("a");
        var sessions = Sessions();
        await On(world.Cluster.Silos[0], ReconcileAsync);
        var session = await CreateAsync(sessions, "a");
        await On(world.Cluster.Silos[1], () => StartAsync(sessions, session));
        await world.Debugger.NoticedAsync(session.Id, "Paused");
        await world.Debugger.AttachReportedAsync(session.Id);
        await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Resume);
        await world.Debugger.NoticedAsync(session.Id, "Completed");
        await sessions.DeleteAsync(session.Id, CancellationToken.None);
        var host = await world.HostOfAsync(session.Id);
        host.Should().Be(world.Cluster.Silos[1]);
        await world.Cluster.KillAsync(host);
        world.Clock.Advance(TimeSpan.FromSeconds(61));

        await ReconcileAsync();

        var finished = await world.FinishedAsync(session.Id);
        world.Board.CountOf("a").Should().Be(2);
        finished.Outcome.Should().Be(MachineRunOutcome.Failed);
    }

    [Fact]
    public async Task A_debug_run_still_holds_at_a_breakpoint_after_a_trigger_wait()
    {
        await StartWorldAsync(AroundAWait);
        world.Waits.Trigger("w", ["k"]);
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "b");
        await StartAsync(sessions, session);
        var parked = await world.ParkedAsync(session.Id);
        await world.Grain(world.Cluster.Silos[0], session.Id).Settled(CancellationToken.None);
        await world.Cluster.Silos[0].Grains.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero);

        await world.Grain(world.Cluster.Silos[1], session.Id)
            .Deliver(new WorkflowRunDelivery("k", parked.WaitSequence, null, null));

        await world.Debugger.NoticedAsync(session.Id, "Paused");
        (await ViewAsync(sessions, session.Id)).CurrentPauseNodeId.Should().Be("b");
        world.Board.CountOf("b").Should().Be(0);
    }

    [Fact]
    public async Task A_debug_session_ends_with_the_first_attempt_and_the_next_attempt_runs_without_pausing()
    {
        await StartWorldAsync(TwoProbes);
        await RetryTwiceAsync(initialDelayMs: 1);
        world.Board.Fail("a");
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "a");
        await StartAsync(sessions, session);
        await world.Debugger.NoticedAsync(session.Id, "Paused");

        await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Resume);

        (await world.Debugger.NoticedAsync(session.Id, "Completed"))[^1].Payload.Should().Be("Failed");
        await world.UntilAsync(
            session.Id,
            row =>
            {
                world.Clock.Advance(TimeSpan.FromSeconds(1));
                return row.State == MachineRunState.Finished;
            },
            "the second attempt did not finish");
        world.Board.CountOf("a").Should().Be(2);
        world.Debugger.Of(session.Id).Should().ContainSingle(notice => notice.Kind == "Paused");
    }

    [Fact]
    public async Task Commands_that_do_not_apply_are_answered_by_name()
    {
        await StartWorldAsync(TwoProbes);
        var sessions = Sessions();
        var session = await CreateAsync(sessions);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        await StartAsync(sessions, session);
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);

        var running = await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Step);
        var unknown = await CommandAsync(sessions, Guid.NewGuid(), WorkflowDebugSessionCommand.Step);
        var again = await StartAsync(sessions, session);

        running.Should().Be(new WorkflowDebugSessionAnswer(WorkflowDebugAnswerOutcome.WrongState, "Running"));
        unknown.Outcome.Should().Be(WorkflowDebugAnswerOutcome.NotFound);
        again.Should().Be(new WorkflowDebugStart.AlreadyStarted("Running"));
        hold.Release();
    }

    [Fact]
    public async Task A_start_the_run_mode_refuses_ends_the_session_cancelled()
    {
        await StartWorldAsync(TwoProbes);
        await world.ConfigureWorkflowAsync(world.WorkflowId, WorkflowMode.Single, maxConcurrentRuns: 1);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        await StartPlainRunAsync();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var sessions = Sessions();
        var session = await CreateAsync(sessions);

        var start = await StartAsync(sessions, session);

        start.Should().BeOfType<WorkflowDebugStart.Refused>();
        (await ViewAsync(sessions, session.Id)).Status.Should().Be("Cancelled");
        hold.Release();
    }

    [Fact]
    public async Task A_command_sent_from_the_silo_that_does_not_hold_the_run_releases_its_pause()
    {
        await StartWorldAsync(TwoProbes);
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "a");
        await StartAsync(sessions, session);
        await world.Debugger.NoticedAsync(session.Id, "Paused");
        var host = await world.HostOfAsync(session.Id);
        var elsewhere = Sessions(world.Cluster.Silos.First(silo => !silo.Equals(host)));

        (await CommandAsync(elsewhere, session.Id, WorkflowDebugSessionCommand.Resume)).Outcome
            .Should().Be(WorkflowDebugAnswerOutcome.Applied);

        (await world.FinishedAsync(session.Id)).Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_run_queued_behind_a_debug_run_is_not_taken_for_a_debugged_one()
    {
        await StartWorldAsync(TwoProbes);
        await world.ConfigureWorkflowAsync(world.WorkflowId, WorkflowMode.Queued, maxConcurrentRuns: 1);
        var sessions = Sessions();
        var session = await CreateAsync(sessions, "a");
        await StartAsync(sessions, session);
        await world.Debugger.NoticedAsync(session.Id, "Paused");
        var queued = (await world.FrontDoor(world.Cluster.Silos[0])
            .StartAsync(new WorkflowStartCommand(world.WorkflowId), CancellationToken.None))
            .Should().BeOfType<WorkflowStartResult.Queued>().Which.ExecutionId;

        await CommandAsync(sessions, session.Id, WorkflowDebugSessionCommand.Resume);

        (await world.FinishedAsync(queued)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(queued)).Should().Equal("a", "b");
    }

    private async Task StartWorldAsync((string, string)[] nodes)
    {
        world = await WorkflowRunWorld.StartAsync(
            2, nodes, new WorkflowRunWorldSettings { StoredPrograms = true, RealWorkflowGrain = true, Debugging = true });
        world.Permissions.Shared = true;
    }

    private IWorkflowDebugSessions Sessions(ClusterSilo? silo = null) =>
        world.FrontDoorServices(silo ?? world.Cluster.Silos[0]).GetRequiredService<IWorkflowDebugSessions>();

    private Task<WorkflowDebugSessionView> CreateAsync(IWorkflowDebugSessions sessions, params string[] breakpoints) =>
        sessions.CreateAsync(world.WorkflowId, WorkflowRunWorld.Owner, breakpoints, CancellationToken.None);

    private static Task<WorkflowDebugStart> StartAsync(IWorkflowDebugSessions sessions, WorkflowDebugSessionView session) =>
        sessions.StartAsync(session, null, CancellationToken.None);

    private static async Task<WorkflowDebugSessionView> ViewAsync(IWorkflowDebugSessions sessions, Guid id) =>
        (await sessions.FindAsync(id, CancellationToken.None))!;

    private static Task<WorkflowDebugSessionAnswer> CommandAsync(
        IWorkflowDebugSessions sessions, Guid id, WorkflowDebugSessionCommand command) =>
        sessions.CommandAsync(id, command, null, CancellationToken.None);

    private async Task<Guid> StartPlainRunAsync()
    {
        var result = await world.FrontDoor(world.Cluster.Silos[0])
            .StartAsync(new WorkflowStartCommand(world.WorkflowId), CancellationToken.None);
        return result.Should().BeOfType<WorkflowStartResult.Started>().Which.ExecutionId;
    }

    private async Task<bool> ReconcileAsync()
    {
        await world.Cluster.Silos[0].Grains.GetGrain<IWorkflowGrain>(world.WorkflowId).Reconcile();
        return true;
    }

    private Task WakeAsync(Guid executionId) =>
        world.Grain(world.Cluster.Silos[0], executionId).AsReference<IRemindable>()
            .ReceiveReminder(WorkflowRunSchedule.BackstopReminder, default);

    private static async Task<T> On<T>(ClusterSilo silo, Func<Task<T>> call)
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, silo.Address);
        try
        {
            return await call();
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    private async Task RetryTwiceAsync(int initialDelayMs)
    {
        var services = new ServiceCollection();
        services.AddDbContext<WorkflowDbContext>(options =>
            Microsoft.EntityFrameworkCore.NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(options, world.Cluster.ConnectionString));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var policy = $"{{\"maxAttempts\":2,\"backoffStrategy\":\"fixed\",\"initialDelayMs\":{initialDelayMs}}}";
        await database.ArrangeByHandAsync(() => database.Database.ExecuteSqlAsync(
            $"UPDATE automation.workflows SET retry_policy_json = {policy} WHERE id = {world.WorkflowId}"));
    }

    private sealed class DeletingStarts(IWorkflowStarts inner) : IWorkflowStarts
    {
        public Func<Task> Delete { get; set; } = () => Task.CompletedTask;

        public async Task<WorkflowStartResult> StartAsync(WorkflowStartCommand command, CancellationToken cancellationToken)
        {
            await Delete();
            return await inner.StartAsync(command, cancellationToken);
        }

        public Task<WorkflowStartedProgram> StartWithProgramAsync(WorkflowStartCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
