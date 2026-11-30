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

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class TriggerWakeSourceTests
{
    private static readonly string TriggerId = Guid.NewGuid().ToString("D");

    private sealed record Wired(
        ReeveDbContext Db, Workflow Workflow, WorkflowEngine Engine, WorkflowSuspensionWaker Waker,
        ReeveWorkflowWakeSource Source, IWorkflowSuspensionResumeStore Store);

    private static async Task<Wired> WireAsync(
        string dbName, TimeSpan? retakeAbandonedTakesAfter = null)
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

        var definition = JsonSerializer.Serialize(new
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
                        ["TriggerIds"] = TriggerId,
                        ["TimeoutSeconds"] = 600
                    }
                }
            },
            edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "waiter" } }
        });

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "TriggerWakeSource", null, definition, null, null, true, userId, now);
        await db.SeedWorkflowAsync(workflow);
        await db.SeedWaitableTriggerAsync(workflow.Id, userId, Guid.Parse(TriggerId));

        var options = Options.Create(new WorkflowOptions
        {
            Engine = new WorkflowEngineOptions { ReplicaId = "replica-wake-source" }
        });
        var states = new WorkflowExecutionStateStore(scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());
        var suspensions = new WorkflowSuspensionService(
            scopeFactory, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance);
        var registry = new WorkflowBlockRegistry([new WaitForTriggerBlockFactory()], []);
        var notifier = Substitute.For<Reeve.Application.Automations.IWorkflowExecutionNotifier>();

        var engine = TestWorkflowEngine.Create(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions);
        var resumer = TestWorkflowEngine.Resumer(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions, coordinators: engine.Coordinators);

        var store = new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionResumeStore(scopeFactory, Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All);

        var wakeOptions = new WorkflowSuspensionWakeOptions
        {
            Kinds = [WorkflowSuspensionKind.WaitForTrigger],
            PollInterval = TimeSpan.FromMinutes(5),
            RetakeAbandonedTakesAfter = retakeAbandonedTakesAfter,
            ExpressionNamespaces = [ReeveExpressionNamespaces.Trigger],
            NamespaceScopeFactory = scopeFactory,
        };
        var waker = new WorkflowSuspensionWaker(
            store, resumer, NullLogger.Instance, TestWorkflowEngine.Compiler(scopeFactory, registry), wakeOptions, helperResolver: null,
            scopes: new ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunScopeFactory(scopeFactory));

        var source = new ReeveWorkflowWakeSource(store, NullLogger<ReeveWorkflowWakeSource>.Instance);

        return new Wired(db, workflow, engine, waker, source, store);
    }

    private static async Task<List<WorkflowSuspension>> SuspensionsAsync(Wired wired)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .Where(row => row.WorkflowId == wired.Workflow.Id).ToListAsync();
    }

    private static async Task<List<WorkflowExecutionLog>> JournalsAsync(Wired wired)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .Where(log => log.WorkflowId == wired.Workflow.Id).ToListAsync();
    }

    [Fact]
    public async Task A_trigger_this_host_fired_wakes_the_run_parked_on_it()
    {
        var wired = await WireAsync(nameof(A_trigger_this_host_fired_wakes_the_run_parked_on_it));

        await wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);
        var parked = (await SuspensionsAsync(wired)).Should().ContainSingle().Subject;
        parked.Status.Should().Be(WorkflowSuspensionStatus.Suspended, "the run is waiting on its trigger");

        var wakes = new List<WorkflowSuspensionWake>();
        using (wired.Source.Subscribe((wake, _) =>
               {
                   wakes.Add(wake);
                   return Task.CompletedTask;
               }))
        {
            (await wired.Source.WakeAndNameRunsWaitingForAsync(
                    TriggerId, new Dictionary<string, object?> { ["who"] = "postman" }, CancellationToken.None)).Count
                .Should().Be(1, "one run is parked on this trigger and one subscriber is listening");
        }

        var wake = wakes.Should().ContainSingle().Subject;
        wake.SuspensionId.Should().Be(parked.Id);
        wake.ExecutionLogId.Should().Be(parked.ExecutionLogId,
            "both ids travel: an execution id alone names a row only while its run is parked on one wait");
        wake.Reason.Should().Be(WorkflowSuspensionWakeReasons.Trigger);
        wake.Data.Should().ContainKey("who");

        var moved = false;
        var givenUpAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (!moved && DateTimeOffset.UtcNow < givenUpAt)
        {
            moved = await wired.Waker.WakeNowAsync(wake, CancellationToken.None);
            if (!moved)
                await Task.Delay(250);
        }

        moved.Should().BeTrue("the wake names a parked row whose wait this trigger answers");
        (await JournalsAsync(wired)).Should().ContainSingle()
            .Which.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        (await SuspensionsAsync(wired)).Single().Status.Should().Be(WorkflowSuspensionStatus.Resumed);
    }

    [Fact]
    public async Task A_trigger_id_is_looked_up_under_the_librarys_spelling_and_not_this_hosts()
    {
        var wired = await WireAsync(nameof(A_trigger_id_is_looked_up_under_the_librarys_spelling_and_not_this_hosts));

        await wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);
        (await SuspensionsAsync(wired)).Should().ContainSingle();
        var wakes = new List<WorkflowSuspensionWake>();
        using var _ = wired.Source.Subscribe((wake, _) =>
        {
            wakes.Add(wake);
            return Task.CompletedTask;
        });

        (await wired.Source.WakeAndNameRunsWaitingForAsync(
                Guid.NewGuid().ToString(), payload: null, CancellationToken.None)).Count
            .Should().Be(0, "a trigger nothing is parked on wakes nobody");

        (await wired.Source.WakeAndNameRunsWaitingForAsync($"trigger:{TriggerId}", payload: null, CancellationToken.None)).Count
            .Should().Be(0);

        wakes.Should().BeEmpty();

        (await wired.Source.WakeAndNameRunsWaitingForAsync(TriggerId, payload: null, CancellationToken.None)).Count.Should().Be(1);
        wakes.Should().ContainSingle();
    }

    [Fact]
    public async Task A_run_parked_since_the_last_scan_is_still_woken_by_the_next_fire()
    {
        var wired = await WireAsync(nameof(A_run_parked_since_the_last_scan_is_still_woken_by_the_next_fire));

        using var _ = wired.Source.Subscribe((_, _) => Task.CompletedTask);

        (await wired.Source.WakeAndNameRunsWaitingForAsync(TriggerId, payload: null, CancellationToken.None)).Count
            .Should().Be(0, "nothing is parked yet, and this read is what a later one would have been stale against");

        await wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);
        (await SuspensionsAsync(wired)).Should().ContainSingle("the run is parked, after every read so far");

        (await wired.Source.WakeAndNameRunsWaitingForAsync(TriggerId, payload: null, CancellationToken.None)).Count
            .Should().Be(1, "the fire reads the parked rows itself");
    }

    [Fact]
    public async Task A_disposed_subscription_stops_receiving_wakes()
    {
        var wired = await WireAsync(nameof(A_disposed_subscription_stops_receiving_wakes));

        await wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);
        var wakes = 0;
        var subscription = wired.Source.Subscribe((_, _) =>
        {
            wakes++;
            return Task.CompletedTask;
        });

        (await wired.Source.WakeAndNameRunsWaitingForAsync(TriggerId, payload: null, CancellationToken.None)).Count.Should().Be(1);
        subscription.Dispose();

        (await wired.Source.WakeAndNameRunsWaitingForAsync(TriggerId, payload: null, CancellationToken.None)).Count
            .Should().Be(0, "a source with no subscriber drops its wakes rather than holding them");
        wakes.Should().Be(1);
    }

    [Fact]
    public async Task A_wait_whose_taker_never_re_entered_its_run_is_taken_over()
    {
        var wired = await WireAsync(
            nameof(A_wait_whose_taker_never_re_entered_its_run_is_taken_over),
            retakeAbandonedTakesAfter: TimeSpan.FromMilliseconds(1));

        await wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);
        var parked = (await SuspensionsAsync(wired)).Should().ContainSingle().Subject;

        await TakenAndAbandonedAsync(wired, parked.Id);

        var moved = 0;
        var givenUpAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (moved == 0 && DateTimeOffset.UtcNow < givenUpAt)
        {
            moved = await wired.Waker.WakeOnceAsync(CancellationToken.None);
            if (moved == 0)
                await Task.Delay(250);
        }

        moved.Should().BeGreaterThan(0, "the take is older than the cutoff and its run is still parked at it");
        (await JournalsAsync(wired)).Should().ContainSingle()
            .Which.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
    }

    private static async Task TakenAndAbandonedAsync(Wired wired, Guid suspensionId)
    {
        wired.Db.ClearBoth();
        await wired.Db.WorkflowStore().WorkflowSuspensions
            .Where(row => row.Id == suspensionId)
            .ExecuteUpdateAsync(row => row
                .SetProperty(s => s.Status, WorkflowSuspensionStatus.Resumed)
                .SetProperty(s => s.OutcomeJson, """{"outcome":"satisfied","_resumeReason":"trigger"}""")
                .SetProperty(s => s.ResolvedAtUtc, DateTimeOffset.UtcNow.AddMinutes(-10)));
    }
}
