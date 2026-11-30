using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workflows;

[Collection("InfrastructureIntegration")]
public sealed class RecoverySweepParityTests
{
    private sealed class WalkCounter
    {
        public ConcurrentDictionary<Guid, int> PerRun { get; } = new();

        public void Note(Guid executionId) => PerRun.AddOrUpdate(executionId, 1, (_, n) => n + 1);
    }

    private sealed class CountingBlock(WalkCounter counter) : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs,
            WorkflowBlockContext context,
            CancellationToken cancellationToken)
        {
            counter.Note(context.ExecutionId);
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["seen"] = true });
        }
    }

    private sealed class CountingBlockFactory(WalkCounter counter) : IWorkflowBlockFactory
    {
        public string BlockTypeId => "recovery-parity-counter";
        public string DisplayName => "Recovery Parity Counter";
        public string Description => "Counts how many times a run walked its body.";
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

        public bool IsIdempotent => true;

        public IWorkflowBlockPlugin Create() => new CountingBlock(counter);
    }

    private sealed record Wired(
        ReeveDbContext Db, Workflow Workflow, WorkflowEngine Engine, WorkflowExecutionStateStore States,
        WorkflowRunRecoverySweep Sweep, WalkCounter Counter);

    private const string ReplicaId = "replica-recovery-parity";

    private const string EmptyCheckpoint = "{}";

    private static async Task<Wired> WireAsync(string dbName, bool withWait)
    {
        var db = TestDbContextFactory.Create(dbName);
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false));
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddLogging();
        services.AddScoped<IWorkflowAuditSink, ReeveWorkflowAuditSink>();
        services.AddScoped(_ => Substitute.For<IWorkflowAuthorization>());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var triggerId = Guid.NewGuid();
        var nodes = new List<object> { new { id = "wf-in", blockTypeId = "WorkflowInput" } };
        var connections = new List<object>();
        if (withWait)
        {
            nodes.Add(new
            {
                id = "waiter",
                blockTypeId = "WaitForTrigger",
                configuration = new Dictionary<string, object?>
                {
                    ["TriggerIds"] = triggerId.ToString(),
                    ["TimeoutSeconds"] = 3600
                }
            });
            connections.Add(new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "waiter" });
        }
        else
        {
            nodes.Add(new { id = "body", blockTypeId = "recovery-parity-counter" });
            connections.Add(new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "body" });
        }

        var definition = JsonSerializer.Serialize(new { nodes = nodes, edges = connections });

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "RecoverySweepParity", null, definition, null, null, true, userId, now);
        await db.SeedWorkflowAsync(workflow);
        if (withWait)
            await db.SeedWaitableTriggerAsync(workflow.Id, userId, triggerId);

        var counter = new WalkCounter();
        var options = Options.Create(new WorkflowOptions
        {
            Engine = new WorkflowEngineOptions { ReplicaId = ReplicaId }
        });
        var states = new WorkflowExecutionStateStore(scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());
        var suspensions = new WorkflowSuspensionService(
            scopeFactory, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance);
        var registry = new WorkflowBlockRegistry(
            [new WaitForTriggerBlockFactory(), new CountingBlockFactory(counter)], []);
        var notifier = Substitute.For<Reeve.Application.Automations.IWorkflowExecutionNotifier>();

        var engine = TestWorkflowEngine.Create(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions);
        var resumer = TestWorkflowEngine.Resumer(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions, coordinators: engine.Coordinators);

        var recoveryOptions = new WorkflowRunRecoveryOptions
        {
            Enabled = true,
            AbandonedAfter = TimeSpan.FromSeconds(1),
            BatchSize = 50
        };
        var sweep = new WorkflowRunRecoverySweep(
            engine,
            states,
            new ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunRecoveryStore(scopeFactory),
            recoveryOptions,
            ReplicaId,
            NullLogger.Instance,
            resumer);

        return new Wired(db, workflow, engine, states, sweep, counter);
    }

    private static async Task LooksMidFlightAsync(Wired wired, Guid executionId) =>
        await wired.Db.Database.ExecuteSqlAsync($"""
            UPDATE automation.workflow_executions_state
            SET    status = 'Running', completed_at_utc = NULL
            WHERE  execution_id = {executionId};
            UPDATE automation.workflow_execution_logs
            SET    status = {(int)WorkflowExecutionStatus.Running}, completed_at_utc = NULL
            WHERE  workflow_id = {wired.Workflow.Id};
            """);

    private static async Task AbandonAsync(Wired wired, Guid executionId) =>
        await wired.Db.Database.ExecuteSqlAsync($"""
            UPDATE automation.workflow_executions_state
            SET    last_transition_utc = last_transition_utc - INTERVAL '10 minutes',
                   owned_by_replica_id = NULL
            WHERE  execution_id = {executionId}
            """);

    private static async Task<WorkflowExecutionState?> RowAsync(Wired wired, Guid executionId)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowExecutionStates.AsNoTracking()
            .FirstOrDefaultAsync(row => row.ExecutionId == executionId);
    }

    private static async Task<List<WorkflowSuspension>> SuspensionsAsync(Wired wired)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .Where(row => row.WorkflowId == wired.Workflow.Id).ToListAsync();
    }

    [Fact]
    public async Task A_run_whose_replica_died_is_claimed_and_its_row_left_terminal()
    {
        var wired = await WireAsync(nameof(A_run_whose_replica_died_is_claimed_and_its_row_left_terminal), withWait: false);

        await wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);
        var executionId = await FirstExecutionIdAsync(wired);
        (await RowAsync(wired, executionId)).Should().NotBeNull();
        wired.Counter.PerRun.Values.Sum().Should().Be(1, "the run walked its body once before its replica died");

        await LooksMidFlightAsync(wired, executionId);
        await AbandonAsync(wired, executionId);

        (await wired.Sweep.SweepAsync(CancellationToken.None))
            .Should().Be(1, "the abandoned row is the one row this pass has to claim");

        var after = await RowAsync(wired, executionId);
        after.Should().NotBeNull();
        after!.Status.Should().BeOneOf(
            nameof(WorkflowRunStateStatus.Completed), nameof(WorkflowRunStateStatus.Failed),
            nameof(WorkflowRunStateStatus.Cancelled),
            "a claimed row that is left non-terminal is re-dispatched every cutoff for ever");

        (await wired.Sweep.SweepAsync(CancellationToken.None))
            .Should().Be(0, "and a second pass finds nothing, because the first one finished with it");
    }

    [Fact]
    public async Task A_run_another_run_started_is_ended_rather_than_replayed()
    {
        var wired = await WireAsync(nameof(A_run_another_run_started_is_ended_rather_than_replayed), withWait: false);

        await wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);
        var executionId = await FirstExecutionIdAsync(wired);
        wired.Counter.PerRun.Values.Sum().Should().Be(1);

        await LooksMidFlightAsync(wired, executionId);
        await wired.Db.Database.ExecuteSqlAsync($"""
            UPDATE automation.workflow_executions_state
            SET    parent_execution_id = {Guid.NewGuid()}, variables_json = CAST({EmptyCheckpoint} AS jsonb)
            WHERE  execution_id = {executionId}
            """);
        await AbandonAsync(wired, executionId);

        (await wired.Sweep.SweepAsync(CancellationToken.None)).Should().Be(1);

        wired.Counter.PerRun.Values.Sum().Should().Be(1,
            "a child replayed as a root run walks its body a second time, which is the whole objection");
        var after = await RowAsync(wired, executionId);
        after.Should().NotBeNull();

        after!.Status.Should().Be(nameof(WorkflowRunStateStatus.Failed));
        after!.FailureReason.Should().Be(WorkflowRunRecoverySweep.DispatchedByAnotherRunReason,
            "and the row says which of the sweep's five rules ended it, which is the half that has to survive "
            + "the swap: Reeve's runner wrote its own constant of the same name");
    }

    [Fact]
    public async Task A_parked_run_is_left_alone_by_the_sweep()
    {
        var wired = await WireAsync(nameof(A_parked_run_is_left_alone_by_the_sweep), withWait: true);

        await wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);
        (await SuspensionsAsync(wired)).Should().ContainSingle()
            .Which.Status.Should().Be(WorkflowSuspensionStatus.Suspended);

        var executionId = await FirstExecutionIdAsync(wired);
        var before = await RowAsync(wired, executionId);
        before.Should().NotBeNull();
        await AbandonAsync(wired, executionId);

        (await wired.Sweep.SweepAsync(CancellationToken.None))
            .Should().Be(0, "a parked run is the waker's, and no age makes it the sweep's");

        var after = await RowAsync(wired, executionId);
        after.Should().NotBeNull();
        after!.Status.Should().Be(before!.Status, "the sweep must not have moved it at all");
        (await SuspensionsAsync(wired)).Single().Status.Should().Be(WorkflowSuspensionStatus.Suspended);
    }

    private static async Task<Guid> FirstExecutionIdAsync(Wired wired)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowExecutionStates.AsNoTracking()
            .Where(row => row.WorkflowId == wired.Workflow.Id)
            .OrderBy(row => row.StartedAtUtc)
            .Select(row => row.ExecutionId)
            .FirstAsync();
    }
}
