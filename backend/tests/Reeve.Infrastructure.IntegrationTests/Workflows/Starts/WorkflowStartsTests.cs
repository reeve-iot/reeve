using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Starts;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
using Xunit;
using AbstractionsFire = ReeveWorkflow.Abstractions.WorkflowFire;

namespace Reeve.Infrastructure.IntegrationTests.Workflows.Starts;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowStartsTests : IAsyncDisposable
{
    private const string Probe = ProbeLeafBlock.TypeId;

    private static readonly (string, string)[] OneProbe = [("a", Probe)];

    private static readonly (string, string)[] AroundAWait = [("a", Probe), ("w", WaitBlock.DefaultTypeId), ("b", Probe)];

    private static readonly (string, string)[] Calling = [("a", Probe), ("c", "SubWorkflow")];

    private WorkflowRunWorld world = null!;

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_manual_start_is_stored_running_pinned_and_sent_to_the_run_grain()
    {
        await StartWorldAsync(Calling, callee: OneProbe);
        var hold = world.Board.HoldFirst("a", honorsCancellation: true);

        var result = await StartAsync(new WorkflowStartCommand(world.WorkflowId));

        var id = result.Should().BeOfType<WorkflowStartResult.Started>().Which.ExecutionId;
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Running);
        (await world.ImageAsync(id)).PinnedVersions.ToDictionary(pin => pin.WorkflowId, pin => pin.VersionId).Should()
            .BeEquivalentTo(new Dictionary<Guid, Guid>
            {
                [world.WorkflowId] = world.VersionOf(world.WorkflowId),
                [world.CalleeId] = world.VersionOf(world.CalleeId),
            });
        hold.Release();
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_run_of_one_block_writes_five_times_reads_no_run_and_records_its_block_once()
    {
        world = await WorkflowRunWorld.StartAsync(2, [("a", CallingOutBlock.TypeId)], new WorkflowRunWorldSettings
        {
            StoredPrograms = true,
            RealWorkflowGrain = true,
            RetryInterval = TimeSpan.FromHours(1),
            ExtraBlocks = [new CallingOutBlock()],
        });
        world.Permissions.Shared = true;
        await RunToItsReleaseAsync();
        using var statements = new DatabaseStatements(new NpgsqlConnectionStringBuilder(world.Cluster.ConnectionString).Database!);

        var id = await RunToItsReleaseAsync();

        var driving = statements.Taken().Where(DrivesARun).Select(statement => statement.TrimStart()).ToList();
        driving.Should().HaveCount(5).And.NotContain(statement => statement.StartsWith("SELECT", StringComparison.Ordinal));
        (await world.StepNodesAsync(id)).Should().Equal("a");
        (await world.EntryMessagesAsync(id)).Should().Equal(CallingOutBlock.Message);
        world.Live.Told.Where(told => told.ExecutionId == id).Select(told => told.Said).Should().Equal("started a", "completed a");
    }

    [Fact]
    public async Task A_release_gives_the_place_to_the_run_that_waits_and_records_its_block_once()
    {
        await StartWorldAsync(OneProbe);
        await world.ConfigureWorkflowAsync(world.WorkflowId, WorkflowMode.Queued, maxConcurrentRuns: 1);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var first = (await StartAsync(new WorkflowStartCommand(world.WorkflowId))).Should().BeOfType<WorkflowStartResult.Started>().Which;
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        var second = (await StartAsync(new WorkflowStartCommand(world.WorkflowId))).Should().BeOfType<WorkflowStartResult.Queued>().Which;

        hold.Release();
        await world.Arrivals.ReleaseHandledAsync(second.ExecutionId);

        (await world.RowAsync(first.ExecutionId)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.RowAsync(second.ExecutionId)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(second.ExecutionId)).Should().Equal("a");
        world.Board.CountOf("a").Should().Be(2);
    }

    [Fact]
    public async Task A_started_run_whose_silo_is_killed_during_a_leaf_is_finished_by_another_silo_with_its_history()
    {
        await StartWorldAsync([("a", Probe), ("b", Probe)]);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var result = await StartAsync(new WorkflowStartCommand(world.WorkflowId));
        var id = result.Should().BeOfType<WorkflowStartResult.Started>().Which.ExecutionId;
        var victim = world.Silo(await hold.Entered.WaitAsync(WorkflowRunWorld.Generous));

        await world.Cluster.KillAsync(victim);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.Executions.Where(execution => execution.Node == "b").Should().ContainSingle().Which.Silo.Should().NotBe(victim.Name);
        (await world.LogAsync(id)).Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        (await world.StepNodesAsync(id)).Should().Equal("a", "b");
    }

    [Fact]
    public async Task A_started_run_that_parks_is_resumed_on_the_program_it_started_with()
    {
        await StartWorldAsync(AroundAWait);

        await ParkDeactivateAndDeliverAsync();
    }

    [Fact]
    public async Task A_started_run_that_parks_inside_a_callee_is_resumed_on_the_program_it_started_with()
    {
        await StartWorldAsync(Calling, callee: AroundAWait.Skip(1).ToArray());

        await ParkDeactivateAndDeliverAsync();
    }

    [Fact]
    public async Task A_queued_workflow_over_its_budget_answers_queued()
    {
        await StartOverBudgetAsync(WorkflowMode.Queued);

        var result = await StartAsync(new WorkflowStartCommand(world.WorkflowId));

        var id = result.Should().BeOfType<WorkflowStartResult.Queued>().Which.ExecutionId;
        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Queued);
    }

    [Fact]
    public async Task A_single_workflow_that_already_runs_does_not_start()
    {
        await StartOverBudgetAsync(WorkflowMode.Single);

        var result = await StartAsync(new WorkflowStartCommand(world.WorkflowId));

        result.Should().BeOfType<WorkflowStartResult.NotStarted>().Which.Outcome.Should().Be("skipped");
        (await world.RunIdsAsync(world.WorkflowId)).Should().ContainSingle();
    }

    [Fact]
    public async Task An_overflow_set_to_error_is_a_concurrency_refusal()
    {
        await StartOverBudgetAsync(WorkflowMode.Parallel, WorkflowOverflowBehavior.Error);

        var start = () => StartAsync(new WorkflowStartCommand(world.WorkflowId));

        (await start.Should().ThrowAsync<WorkflowConcurrencyException>()).Which.Message.Should().Contain("rejected trigger");
    }

    [Fact]
    public async Task A_restart_of_a_running_workflow_answers_that_the_restart_is_pending()
    {
        await StartOverBudgetAsync(WorkflowMode.Restart);

        var result = await StartAsync(new WorkflowStartCommand(world.WorkflowId));

        result.Should().BeOfType<WorkflowStartResult.RestartPending>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_workflow_with_no_blocks_is_refused_without_a_row_and_audited_only_for_a_trigger(bool fromTrigger)
    {
        await StartWorldAsync([]);
        var command = fromTrigger
            ? new WorkflowStartCommand(world.WorkflowId) { Fire = new AbstractionsFire { TriggerId = Guid.NewGuid() } }
            : new WorkflowStartCommand(world.WorkflowId);

        var start = () => StartAsync(command);

        (await start.Should().ThrowAsync<WorkflowStartRefusedException>()).Which.Code
            .Should().Be(MachineKernelRules.RunEndsAtStart);
        (await world.RunIdsAsync(world.WorkflowId)).Should().BeEmpty();
        (await world.HistoryAsync(world.WorkflowId)).Should().BeEmpty();
        if (fromTrigger)
        {
            var audit = world.Audits.Events.Should().ContainSingle().Which;
            audit.Kind.Should().Be(ReeveWorkflowAuditSink.RefusedAtStart);
            audit.SubjectId.Should().Be(world.WorkflowId);
            audit.Data.Should().BeOfType<WorkflowAdmissionAuditData>().Which.Reason
                .Should().Be(MachineKernelRules.RunEndsAtStart);
        }
        else
        {
            world.Audits.Events.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task A_version_that_does_not_compile_leaves_one_ended_history_row_and_no_run()
    {
        await StartWorldAsync([("a", "no-such-block")]);

        var start = () => StartAsync(new WorkflowStartCommand(world.WorkflowId));

        await start.Should().ThrowAsync<WorkflowDoesNotCompileException>();
        await RefusedWithOneHistoryRowAsync();
    }

    [Fact]
    public async Task A_callee_with_an_execution_timeout_leaves_one_ended_history_row_and_no_run()
    {
        await StartWorldAsync(Calling, callee: OneProbe);
        await world.ConfigureWorkflowAsync(world.CalleeId, executionTimeoutSeconds: 30);

        var start = () => StartAsync(new WorkflowStartCommand(world.WorkflowId));

        await start.Should().ThrowAsync<WorkflowStartFindingsException>();
        await RefusedWithOneHistoryRowAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_workflow_that_is_switched_off_is_refused_with_the_hosts_code(bool callee)
    {
        await StartWorldAsync(Calling, callee: OneProbe);
        world.Enablement.SwitchOff(callee ? world.CalleeId : world.WorkflowId);

        var start = () => StartAsync(new WorkflowStartCommand(world.WorkflowId));

        (await start.Should().ThrowAsync<WorkflowStartRefusedException>()).Which.Code.Should().Be("workflow-disabled");
        (await world.RunIdsAsync(world.WorkflowId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_callee_whose_owner_may_not_script_refuses_the_whole_start()
    {
        await StartWorldAsync(Calling, callee: [("p", PrivilegedProbeBlock.TypeId)]);
        world.Permissions.Revoke(WorkflowRunWorld.CalleeOwner);

        var start = () => StartAsync(new WorkflowStartCommand(world.WorkflowId));

        await start.Should().ThrowAsync<WorkflowScriptingPermissionException>();
        (await world.RunIdsAsync(world.WorkflowId)).Should().BeEmpty();
    }

    private async Task StartWorldAsync((string, string)[] nodes, (string, string)[]? callee = null)
    {
        world = await WorkflowRunWorld.StartAsync(
            2, nodes,
            new WorkflowRunWorldSettings { StoredPrograms = true, RealWorkflowGrain = true, Callee = callee });
        world.Permissions.Shared = true;
    }

    private async Task StartOverBudgetAsync(
        WorkflowMode mode, WorkflowOverflowBehavior overflow = WorkflowOverflowBehavior.Drop)
    {
        await StartWorldAsync(OneProbe);
        await world.ConfigureWorkflowAsync(world.WorkflowId, mode, maxConcurrentRuns: 1, overflow);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        await StartAsync(new WorkflowStartCommand(world.WorkflowId));
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
    }

    private async Task<Guid> RunToItsReleaseAsync()
    {
        var result = await StartAsync(new WorkflowStartCommand(world.WorkflowId));
        var id = result.Should().BeOfType<WorkflowStartResult.Started>().Which.ExecutionId;
        await world.Arrivals.ReleaseHandledAsync(id);
        return id;
    }

    internal static bool DrivesARun(string statement) =>
        statement.Contains("machine_run", StringComparison.Ordinal)
        || statement.Contains("workflow_execution_log", StringComparison.Ordinal)
        || statement.Contains("execution_node_log", StringComparison.Ordinal);

    private Task<WorkflowStartResult> StartAsync(WorkflowStartCommand command) =>
        world.FrontDoor(world.Cluster.Silos[0]).StartAsync(command, CancellationToken.None);

    private async Task ParkDeactivateAndDeliverAsync()
    {
        world.Waits.Trigger("w", ["k"]);
        var result = await StartAsync(new WorkflowStartCommand(world.WorkflowId));
        var id = result.Should().BeOfType<WorkflowStartResult.Started>().Which.ExecutionId;
        var parked = await world.ParkedAsync(id);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        await world.Grain(world.Cluster.Silos[1], id).Deliver(new WorkflowRunDelivery("k", parked.WaitSequence, null, null));

        var finished = await world.FinishedAsync(id);
        (await world.FailureCodeAsync(id)).Should().BeNull();
        finished.Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    private async Task RefusedWithOneHistoryRowAsync()
    {
        (await world.RunIdsAsync(world.WorkflowId)).Should().BeEmpty();
        var row = (await world.HistoryAsync(world.WorkflowId)).Should().ContainSingle().Which;
        row.Status.Should().Be(WorkflowExecutionStatus.Failed);
        (await world.EntryMessagesAsync(row.Id)).Should().ContainSingle();
    }
}

internal sealed class CallingOutBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
{
    public const string TypeId = "calling-out";

    public const string Message = "called out";

    public string BlockTypeId => TypeId;

    public string DisplayName => TypeId;

    public string Description => "";

    public string Category => "Actions";

    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => this;

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        context.Services.GetRequiredService<IWorkflowHttpCallRecorder>()
            .Append(new RecordedHttpCall(context.NodeId!, TypeId, Message, "{}", LogEntryLevel.Info));
        return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
    }
}
