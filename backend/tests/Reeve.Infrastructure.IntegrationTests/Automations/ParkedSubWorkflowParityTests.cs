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
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class ParkedSubWorkflowParityTests
{
    private sealed record Wired(
        ReeveDbContext Db, Workflow Parent, Workflow Child,
        WorkflowEngine Engine, WorkflowRunResumer Resumer, WorkflowSuspensionWaker Waker, TimeSpan SettleFor);

    private sealed class EngineHolder
    {
        public WorkflowEngine? Engine { get; set; }
    }

    private static async Task<Wired> WireAsync(string dbName)
    {
        var db = TestDbContextFactory.Create(dbName);
        var engineHolder = new EngineHolder();
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false));
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddLogging();
        services.AddScoped<ReeveWorkflow.Core.Hosting.IWorkflowAuditSink,
            Reeve.Infrastructure.Automations.Seams.ReeveWorkflowAuditSink>();
        services.AddScoped(_ => TestWorkflowEngine.NoCapabilities);
        services.AddScoped(_ => Substitute.For<IWorkflowService>());
        services.AddSingleton<IWorkflowEngine>(_ => engineHolder.Engine!);
        services.AddSingleton(TestWorkflowEnabledGate.AllEnabled);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var childId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var childDefinition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "wf-in", blockTypeId = "WorkflowInput" },
                new
                {
                    id = "waiter",
                    blockTypeId = "WaitForTrigger",
                    configuration = new Dictionary<string, object?>
                    {
                        ["TriggerIds"] = triggerId.ToString(),
                        ["TimeoutSeconds"] = 600
                    }
                }
            },
            edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "waiter" } }
        });
        var parentDefinition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "wf-in", blockTypeId = "WorkflowInput" },
                new { id = "sub", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = childId.ToString() } }
            },
            edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "sub" } }
        });

        var child = SeededWorkflow.New(childId, "ParkedSubWorkflowChild", null, childDefinition, null, null, true, userId, now);
        var parent = SeededWorkflow.New(Guid.NewGuid(), "ParkedSubWorkflowParent", null, parentDefinition, null, null, true, userId, now);
        await db.SeedWorkflowAsync(child);
        await db.SeedWaitableTriggerAsync(childId, userId, triggerId);
        await db.SeedWorkflowAsync(parent);

        var options = Options.Create(new WorkflowOptions
        {
            Engine = new WorkflowEngineOptions { ReplicaId = "replica-sub-parity" }
        });
        var states = new WorkflowExecutionStateStore(scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());
        var suspensions = new WorkflowSuspensionService(
            scopeFactory, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance);
        var registry = new WorkflowBlockRegistry(
            [new WaitForTriggerBlockFactory(), new AuthorizingSubWorkflowBlockFactory()], []);
        var notifier = Substitute.For<Reeve.Application.Automations.IWorkflowExecutionNotifier>();

        var engine = TestWorkflowEngine.Create(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions);
        engineHolder.Engine = engine;
        var resumer = TestWorkflowEngine.Resumer(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions, coordinators: engine.Coordinators);
        var wakeOptions = new WorkflowSuspensionWakeOptions
        {
            Kinds = [.. ServiceCollectionExtensions.WakerKinds],
            ExpressionNamespaces = [ReeveExpressionNamespaces.Trigger],
            NamespaceScopeFactory = scopeFactory,
        };
        var waker = new WorkflowSuspensionWaker(
            new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionResumeStore(scopeFactory, Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All),
            resumer, NullLogger.Instance,
            TestWorkflowEngine.Compiler(scopeFactory, registry), wakeOptions,
            helperResolver: null,
            scopes: new ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunScopeFactory(scopeFactory));

        return new Wired(db, parent, child, engine, resumer, waker, wakeOptions.SettleFor);
    }

    private static async Task<List<WorkflowExecutionLog>> JournalsAsync(Wired wired, Guid workflowId)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .Where(log => log.WorkflowId == workflowId).ToListAsync();
    }

    private static async Task<List<WorkflowSuspension>> SuspensionsAsync(Wired wired, Guid workflowId)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .Where(row => row.WorkflowId == workflowId).ToListAsync();
    }

    [Fact]
    public async Task A_run_parked_on_the_sub_workflow_it_started_is_carried_on_by_the_waker()
    {
        var wired = await WireAsync(nameof(A_run_parked_on_the_sub_workflow_it_started_is_carried_on_by_the_waker));

        (await wired.Engine.ExecuteAsync(wired.Parent.Id, fire: null, inputParameters: null))
            .Should().BeEmpty("the parent has not passed its sub-workflow node yet");

        var childWait = (await SuspensionsAsync(wired, wired.Child.Id)).Should().ContainSingle().Subject;
        childWait.Kind.Should().Be(WorkflowSuspensionKind.WaitForTrigger, "the child waits on a trigger");
        var parked = (await SuspensionsAsync(wired, wired.Parent.Id)).Should().ContainSingle().Subject;
        parked.Kind.Should().Be(WorkflowSuspensionKind.SubWorkflow,
            "a child that suspended has produced no outputs, so the parent parks on it rather than walking past "
            + "the block with nothing — which is what it did before the library's 5.5.0");
        parked.Status.Should().Be(WorkflowSuspensionStatus.Suspended);

        await wired.Resumer.ResumeFromSuspensionAsync(new ResumeContext
        {
            SuspensionId = childWait.Id,
            ExecutionLogId = childWait.ExecutionLogId,
            WorkflowId = childWait.WorkflowId,
            BlockId = childWait.BlockId,
            Kind = childWait.Kind,
            OutcomeJson = """{"outcome":"satisfied"}""",
            StatePayloadJson = childWait.StatePayloadJson,
            SuspendedAtUtc = childWait.SuspendedAtUtc
        }, CancellationToken.None);

        (await JournalsAsync(wired, wired.Child.Id)).Should().ContainSingle()
            .Which.Status.Should().Be(WorkflowExecutionStatus.Succeeded, "the child is over; only the parent is parked");
        (await JournalsAsync(wired, wired.Parent.Id)).Should().ContainSingle()
            .Which.Status.Should().Be(WorkflowExecutionStatus.Running,
                "a child ending does not itself resume the parent — a waker pass is what reads the ended child");

        var moved = 0;
        var givenUpAt = DateTimeOffset.UtcNow + wired.SettleFor + TimeSpan.FromSeconds(20);
        while (moved == 0 && DateTimeOffset.UtcNow < givenUpAt)
        {
            await Task.Delay(250);
            moved = await wired.Waker.WakeOnceAsync(CancellationToken.None);
        }

        moved.Should().Be(1, "the parked parent is the one row a pass has to move, and no pass ever moved it");

        (await JournalsAsync(wired, wired.Parent.Id)).Should().ContainSingle()
            .Which.Status.Should().Be(WorkflowExecutionStatus.Succeeded,
                "nothing else in Reeve moves this row: the resume runner's claim leaves a Suspended row alone by "
                + "construction, Reeve's own resumption service wakes triggers and templates, and the library's "
                + "sweep is off here");
        (await SuspensionsAsync(wired, wired.Parent.Id)).Single().Status
            .Should().Be(WorkflowSuspensionStatus.Resumed);
    }
}
