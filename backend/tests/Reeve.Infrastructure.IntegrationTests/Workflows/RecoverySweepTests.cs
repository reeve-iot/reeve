using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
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
public sealed class RecoverySweepTests
{
    private const string ReplicaId = "replica-recovery-sweep";

    private sealed class WalkCounter
    {
        public System.Collections.Concurrent.ConcurrentDictionary<Guid, int> PerRun { get; } = new();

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

    private sealed class OnceOnlyBlockFactory(WalkCounter counter) : IWorkflowBlockFactory
    {
        public string BlockTypeId => "recovery-sweep-once-only";
        public string DisplayName => "Recovery Sweep Once Only";
        public string Description => "Counts its runs and refuses to be replayed.";
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

        public bool IsIdempotent => false;

        public IWorkflowBlockPlugin Create() => new CountingBlock(counter);
    }

    private sealed record Wired(
        ReeveDbContext Db, IServiceScopeFactory Scopes, WorkflowEngine Engine,
        WorkflowExecutionStateStore States, WorkflowSuspensionService Suspensions,
        WorkflowRunRecoverySweep Sweep, WalkCounter Counter, Guid UserId);

    private static Wired Wire(
        string dbName, IWorkflowBlockFactory[] blocks, WalkCounter counter,
        int? parkThresholdSeconds = null, TimeSpan? giveUpOnRefusalAfter = null)
    {
        var db = TestDbContextFactory.Create(dbName);
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ =>
            TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false));
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddLogging();
        services.AddScoped<IWorkflowAuditSink, ReeveWorkflowAuditSink>();
        services.AddScoped(_ => Substitute.For<IWorkflowAuthorization>());
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var options = Options.Create(new WorkflowOptions
        {
            Engine = new WorkflowEngineOptions
            {
                ReplicaId = ReplicaId,
                ResumeMaxBatch = 50,
                DurableSleepParkWhenAtLeastSeconds = parkThresholdSeconds
            }
        });
        var states = new WorkflowExecutionStateStore(
            scopes, Substitute.For<ILogger<WorkflowExecutionStateStore>>());
        var suspensions = new WorkflowSuspensionService(
            scopes, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance);
        var registry = new WorkflowBlockRegistry(blocks, []);
        var notifier = Substitute.For<Reeve.Application.Automations.IWorkflowExecutionNotifier>();

        var engine = TestWorkflowEngine.Create(
            scopes, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions);
        var resumer = TestWorkflowEngine.Resumer(
            scopes, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions, coordinators: engine.Coordinators);

        var sweep = new WorkflowRunRecoverySweep(
            engine,
            states,
            new ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunRecoveryStore(scopes),
            new WorkflowRunRecoveryOptions
            {
                Enabled = true,
                AbandonedAfter = TimeSpan.FromSeconds(1),
                BatchSize = 50,
                GiveUpOnRefusalAfter = giveUpOnRefusalAfter ?? TimeSpan.FromHours(1)
            },
            ReplicaId,
            NullLogger.Instance,
            resumer);

        return new Wired(db, scopes, engine, states, suspensions, sweep, counter, userId);
    }

    private static async Task<Workflow> SeedAsync(
        Wired wired, string name, object definition, WorkflowMode? mode = null)
    {
        var now = DateTimeOffset.UtcNow;
        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), name, null, JsonSerializer.Serialize(definition), null, null, true, wired.UserId, now);
        if (mode is { } concurrency)
        {
            workflow.ConfigureConcurrency(
                concurrency, maxConcurrentRuns: 1, maxQueuedRuns: 0, WorkflowOverflowBehavior.Drop, now);
        }

        await wired.Db.SeedWorkflowAsync(workflow);
        return workflow;
    }

    private static async Task AbandonAsync(Wired wired, Guid executionId) =>
        await wired.Db.Database.ExecuteSqlAsync($"""
            UPDATE automation.workflow_executions_state
            SET    last_transition_utc = NOW() - INTERVAL '10 minutes', owned_by_replica_id = NULL
            WHERE  execution_id = {executionId}
            """);

    private static async Task<(Guid DeadRow, WorkflowSuspension Park)> LeaveHalfParkedRunAsync(
        Wired wired, Workflow workflow)
    {
        var now = DateTimeOffset.UtcNow;
        var deadRow = await wired.States.BeginAsync(workflow.Id, 1, "{}", "manual", "replica-dead");
        await wired.States.TransitionAsync(new TransitionRequest
        {
            ExecutionId = deadRow,
            FromStatus = WorkflowExecutionStateStatus.Running,
            ToStatus = WorkflowExecutionStateStatus.Running,
            CurrentBlockPath = "sleep",
            VariablesJson = "{}",
            OwnedByReplicaId = "replica-dead"
        });
        var deadJournal = Guid.NewGuid();
        wired.Db.WorkflowStore().WorkflowExecutionLogs.Add(new WorkflowExecutionLog(
            deadJournal, null, workflow.Id, workflow.CurrentVersionId!.Value, null,
            WorkflowExecutionStatus.Running, now, 1));
        await wired.Db.SaveBothAsync();
        var park = await wired.Suspensions.SuspendAsync(new SuspendRequest
        {
            ExecutionLogId = deadJournal,
            WorkflowId = workflow.Id,
            BlockId = "sleep",
            Kind = WorkflowSuspensionKind.Sleep,
            ConfigJson = """{"durationMs":600000}""",
            StatePayloadJson = JsonSerializer.Serialize(new WorkflowSuspensionStatePayload
            {
                VariablesJson = "{}",
                PreviousOutputsJson = "{}",
                TriggerEnvelopeJson = "{}",
                ExecutionStateId = deadRow
            }, WorkflowGraphHelpers.JsonOptions),
            SuspendedAtUtc = now,
            TimeoutAtUtc = now.AddMinutes(10)
        });
        await AbandonAsync(wired, deadRow);
        wired.Db.ClearBoth();

        return (deadRow, park);
    }

    [Fact]
    public async Task A_run_the_sweep_recovered_leaves_its_park_behind_and_the_next_Single_run_still_starts()
    {
        var counter = new WalkCounter();
        var wired = Wire(
            nameof(A_run_the_sweep_recovered_leaves_its_park_behind_and_the_next_Single_run_still_starts),
            [new ReeveWorkflow.Blocks.WaitForDurationBlockFactory()],
            counter);
        var workflow = await SeedAsync(wired, "SweepLeavesThePark", new
        {
            nodes = new object[]
            {
                new { id = "wf-in", blockTypeId = "WorkflowInput" },
                new { id = "sleep", blockTypeId = "WaitForDuration", configuration = new { DurationMs = 10 } }
            },
            edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "sleep" } }
        }, WorkflowMode.Single);

        var (deadRow, park) = await LeaveHalfParkedRunAsync(wired, workflow);

        (await wired.Sweep.SweepAsync(CancellationToken.None))
            .Should().Be(1, "the half-parked row is the one row this pass has to claim");

        var claimed = await wired.States.GetByIdAsync(deadRow);
        claimed.Should().NotBeNull();
        claimed!.Status.Should().BeOneOf(
            [WorkflowExecutionStateStatus.Completed, WorkflowExecutionStateStatus.Failed,
             WorkflowExecutionStateStatus.Cancelled],
            "a claimed row left non-terminal is re-dispatched every cutoff for ever");

        (await wired.Suspensions.GetByIdAsync(park.Id))!.Status.Should().Be(
            WorkflowSuspensionStatus.Suspended,
            "the library's sweep touches no suspension row — its answer is that a stale park is refused when "
            + "something tries to re-enter it, and that is what the next assertion has to hold in spite of");

        var before = (await wired.States.ListAsync(workflow.Id)).Count;
        await wired.Engine.ExecuteAsync(workflow.Id, fire: null, inputParameters: null);

        var rows = await wired.States.ListAsync(workflow.Id);
        rows.Should().HaveCount(before + 1,
            "the next Single run of this workflow starts: dropped for overflow it would write no row at all");
        rows.Should().Contain(
            row => row.ExecutionId != deadRow && row.Status == WorkflowExecutionStateStatus.Completed,
            "and it runs to the end rather than queueing behind a park nobody owns");
    }

    [Fact]
    public async Task With_parking_on_a_half_parked_Single_run_is_refused_its_replay_until_recovery_gives_it_up()
    {
        var wired = Wire(
            nameof(With_parking_on_a_half_parked_Single_run_is_refused_its_replay_until_recovery_gives_it_up),
            [new ReeveWorkflow.Blocks.WaitForDurationBlockFactory()],
            new WalkCounter(),
            parkThresholdSeconds: 30,
            giveUpOnRefusalAfter: TimeSpan.FromSeconds(1));
        var workflow = await SeedAsync(wired, "ParkCountsForSingle", new
        {
            nodes = new object[]
            {
                new { id = "wf-in", blockTypeId = "WorkflowInput" },
                new { id = "sleep", blockTypeId = "WaitForDuration", configuration = new { DurationMs = 10 } }
            },
            edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "sleep" } }
        }, WorkflowMode.Single);
        var (deadRow, _) = await LeaveHalfParkedRunAsync(wired, workflow);
        await Task.Delay(TimeSpan.FromMilliseconds(1_500));

        (await wired.Sweep.SweepAsync(CancellationToken.None)).Should().Be(1);

        (await wired.States.GetByIdAsync(deadRow))!.Status.Should().Be(
            WorkflowExecutionStateStatus.Failed,
            "a replay that was admitted would have completed; this one was refused by the park its own dead attempt "
            + "left, and given up on at the bound");

        await wired.Engine.ExecuteAsync(workflow.Id, fire: null, inputParameters: null);

        (await wired.States.ListAsync(workflow.Id)).Should().Contain(
            row => row.ExecutionId != deadRow && row.Status == WorkflowExecutionStateStatus.Completed,
            "the park stops counting once its run's row is terminal");
    }

    [Fact]
    public async Task A_block_that_may_not_run_twice_still_runs_when_its_checkpoint_lands()
    {
        var counter = new WalkCounter();
        var wired = Wire(
            nameof(A_block_that_may_not_run_twice_still_runs_when_its_checkpoint_lands),
            [new OnceOnlyBlockFactory(counter)],
            counter);
        var workflow = await SeedAsync(wired, "FencedByItsCheckpoint", new
        {
            nodes = new object[]
            {
                new { id = "wf-in", blockTypeId = "WorkflowInput" },
                new { id = "once", blockTypeId = "recovery-sweep-once-only" }
            },
            edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "once" } }
        });

        await wired.Engine.ExecuteAsync(workflow.Id, fire: null, inputParameters: null);

        var rows = await wired.States.ListAsync(workflow.Id);
        rows.Should().ContainSingle().Which.Status.Should().Be(
            WorkflowExecutionStateStatus.Completed,
            "the checkpoint lands, so the fence lets the block through and the run finishes; a run that ends "
            + "Failed here is WorkflowCheckpointNotWrittenException, which is the fence refusing");
        counter.PerRun.Values.Sum().Should().Be(1, "and the block ran, exactly once");
    }
}
