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
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class LoopParkedWaitRowsTests
{
    private const int Passes = 2;

    private sealed record Wired(
        ReeveDbContext Db, WorkflowEngine Engine, WorkflowRunResumer Resumer, WorkflowSuspensionWaker Waker,
        ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionResumeStore Takes, TimeSpan SettleFor, Guid UserId);

    private sealed class EngineHolder
    {
        public WorkflowEngine? Engine { get; set; }
    }

    private static Wired Wire(string dbName)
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

        var options = Options.Create(new WorkflowOptions
        {
            Engine = new WorkflowEngineOptions { ReplicaId = "replica-loop-parks" }
        });
        var states = new WorkflowExecutionStateStore(scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());
        var suspensions = new WorkflowSuspensionService(
            scopeFactory, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance);
        var registry = new WorkflowBlockRegistry(
        [
            new ForLoopBlockFactory(), new WaitTemplateBlockFactory(), new WaitForTriggerBlockFactory(),
            new AuthorizingSubWorkflowBlockFactory()
        ], []);
        var notifier = Substitute.For<Reeve.Application.Automations.IWorkflowExecutionNotifier>();

        var engine = TestWorkflowEngine.Create(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions);
        engineHolder.Engine = engine;
        var resumer = TestWorkflowEngine.Resumer(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions, coordinators: engine.Coordinators);
        var takes = new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionResumeStore(scopeFactory, Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All);
        var wakeOptions = new WorkflowSuspensionWakeOptions
        {
            Kinds = [.. ServiceCollectionExtensions.WakerKinds],
            ExpressionNamespaces = [ReeveExpressionNamespaces.Trigger],
            NamespaceScopeFactory = scopeFactory,
        };
        var waker = new WorkflowSuspensionWaker(
            takes, resumer, NullLogger.Instance, TestWorkflowEngine.Compiler(scopeFactory, registry), wakeOptions, helperResolver: null,
            scopes: new ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunScopeFactory(scopeFactory));

        return new Wired(db, engine, resumer, waker, takes, wakeOptions.SettleFor, userId);
    }

    private static string LoopAround(object bodyNode) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput" },
            new
            {
                id = "loop",
                blockTypeId = "ForLoop",
                configuration = new Dictionary<string, object?> { ["From"] = 0, ["To"] = Passes },
                subCanvases = new Dictionary<string, object>
                {
                    ["Body"] = new
                    {
                        nodes = new[] { new { id = "in", blockTypeId = "WorkflowInput" }, bodyNode },
                        edges = new[] { new { id = "b1", sourceNodeId = "in", targetNodeId = "wait" } }
                    }
                }
            }
        },
        edges = new[] { new { id = "e1", sourceNodeId = "start", targetNodeId = "loop" } }
    });

    private static async Task<Workflow> SeedAsync(Wired wired, string name, string definition)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, definition, null, null, true, wired.UserId, DateTimeOffset.UtcNow);
        await wired.Db.SeedWorkflowAsync(workflow);
        return workflow;
    }

    private static async Task<List<WorkflowSuspension>> RowsAsync(Wired wired, Guid workflowId)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .Where(row => row.WorkflowId == workflowId).OrderBy(row => row.SuspendedAtUtc).ToListAsync();
    }

    private static async Task<List<WorkflowExecutionLog>> JournalsAsync(Wired wired, Guid workflowId)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .Where(log => log.WorkflowId == workflowId).ToListAsync();
    }

    private static async Task TakeAndResumeAsync(Wired wired, Guid workflowId)
    {
        var parked = (await RowsAsync(wired, workflowId))
            .Should().ContainSingle(row => row.Status == WorkflowSuspensionStatus.Suspended).Subject;
        var taken = await wired.Takes.TryResolveAsync(
            parked.Id, WorkflowSuspensionStatus.Resumed, """{"outcome":"satisfied"}""", DateTimeOffset.UtcNow,
            CancellationToken.None);
        taken.Should().NotBeNull("nothing else takes this row");
        (await wired.Resumer.ResumeFromSuspensionAsync(taken!, CancellationToken.None))
            .Should().Be(WorkflowResumeOutcome.Resumed);
    }

    private static async Task WakeUntilMovedAsync(Wired wired)
    {
        var moved = 0;
        var givenUpAt = DateTimeOffset.UtcNow + wired.SettleFor + TimeSpan.FromSeconds(20);
        while (moved == 0 && DateTimeOffset.UtcNow < givenUpAt)
        {
            await Task.Delay(250);
            moved = await wired.Waker.WakeOnceAsync(CancellationToken.None);
        }

        moved.Should().Be(1, "the parked parent is the one row a pass has to move");
    }

    [Fact]
    public async Task A_WaitTemplate_in_a_two_pass_ForLoop_parks_twice_at_one_node_and_the_run_finishes()
    {
        var wired = Wire(nameof(A_WaitTemplate_in_a_two_pass_ForLoop_parks_twice_at_one_node_and_the_run_finishes));
        var workflow = await SeedAsync(wired, "LoopWaitTemplate", LoopAround(new
        {
            id = "wait",
            blockTypeId = "WaitTemplate",
            configuration = new Dictionary<string, object?> { ["Expression"] = "expr:false", ["TimeoutSeconds"] = 600 }
        }));

        await wired.Engine.ExecuteAsync(workflow.Id, fire: null, inputParameters: null);
        for (var pass = 1; pass <= Passes; pass++)
        {
            (await RowsAsync(wired, workflow.Id)).Should().HaveCount(pass, $"pass {pass} parked a row of its own");
            await TakeAndResumeAsync(wired, workflow.Id);
        }

        var journal = (await JournalsAsync(wired, workflow.Id)).Should().ContainSingle().Subject;
        journal.Status.Should().Be(WorkflowExecutionStatus.Succeeded, journal.ErrorMessage);
        var rows = await RowsAsync(wired, workflow.Id);
        rows.Should().HaveCount(Passes, "one park per pass, and no other");
        rows.Should().NotBeEmpty().And.OnlyContain(row => row.BlockId == "wait" && row.Kind == WorkflowSuspensionKind.WaitTemplate
            && row.ExecutionLogId == journal.Id && row.Status == WorkflowSuspensionStatus.Resumed);
    }

    [Fact]
    public async Task A_SubWorkflow_whose_child_waits_in_a_two_pass_ForLoop_parks_twice_at_one_node_and_the_run_finishes()
    {
        var wired = Wire(nameof(A_SubWorkflow_whose_child_waits_in_a_two_pass_ForLoop_parks_twice_at_one_node_and_the_run_finishes));
        var triggerId = Guid.NewGuid();
        var child = await SeedAsync(wired, "LoopSubWorkflowChild", JsonSerializer.Serialize(new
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
                        ["TriggerIds"] = triggerId.ToString(), ["TimeoutSeconds"] = 600
                    }
                }
            },
            edges = new[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "waiter" } }
        }));
        await wired.Db.SeedWaitableTriggerAsync(child.Id, wired.UserId, triggerId);
        var parent = await SeedAsync(wired, "LoopSubWorkflowParent", LoopAround(new
        {
            id = "wait",
            blockTypeId = "SubWorkflow",
            configuration = new Dictionary<string, object?> { ["WorkflowId"] = child.Id.ToString() }
        }));

        await wired.Engine.ExecuteAsync(parent.Id, fire: null, inputParameters: null);
        for (var pass = 1; pass <= Passes; pass++)
        {
            (await RowsAsync(wired, parent.Id)).Should().HaveCount(pass, $"pass {pass} parked the parent on its child");
            await TakeAndResumeAsync(wired, child.Id);
            await WakeUntilMovedAsync(wired);
        }

        var journal = (await JournalsAsync(wired, parent.Id)).Should().ContainSingle().Subject;
        journal.Status.Should().Be(WorkflowExecutionStatus.Succeeded, journal.ErrorMessage);
        var rows = await RowsAsync(wired, parent.Id);
        rows.Should().HaveCount(Passes, "one park per pass, and no other");
        rows.Should().NotBeEmpty().And.OnlyContain(row => row.BlockId == "wait" && row.Kind == WorkflowSuspensionKind.SubWorkflow
            && row.ExecutionLogId == journal.Id && row.Status == WorkflowSuspensionStatus.Resumed);
        (await JournalsAsync(wired, child.Id)).Should().HaveCount(Passes, "each pass started the child once")
            .And.NotBeEmpty().And.OnlyContain(log => log.Status == WorkflowExecutionStatus.Succeeded);
    }
}
