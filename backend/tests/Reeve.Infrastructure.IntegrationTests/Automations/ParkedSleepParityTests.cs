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
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class ParkedSleepParityTests
{
    private const int SleepMs = 1_500;

    private sealed record Wired(ReeveDbContext Db, Workflow Workflow, WorkflowEngine Engine, WorkflowSuspensionWaker Waker);

    private static async Task<Wired> WireAsync(
        string dbName, WorkflowMode mode, int sleepMs = SleepMs, int? parkThresholdSeconds = 1)
    {
        var db = TestDbContextFactory.Create(dbName);
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false));
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddLogging();
        services.AddScoped<ReeveWorkflow.Core.Hosting.IWorkflowAuditSink,
            Reeve.Infrastructure.Automations.Seams.ReeveWorkflowAuditSink>();
        services.AddScoped(_ => Substitute.For<ReeveWorkflow.Core.Hosting.IWorkflowAuthorization>());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;
        var def = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "wf-in", blockTypeId = "WorkflowInput" },
                new { id = "sleep", blockTypeId = "WaitForDuration", configuration = new { DurationMs = sleepMs } }
            },
            edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "sleep" } }
        });
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "ParkedSleepParity", null, def, null, null, true, userId, now);
        workflow.ConfigureConcurrency(mode, maxConcurrentRuns: 1, maxQueuedRuns: 0, WorkflowOverflowBehavior.Drop, now);
        await db.SeedWorkflowAsync(workflow);

        var engineOptions = parkThresholdSeconds is { } threshold
            ? new WorkflowEngineOptions
            {
                ReplicaId = "replica-parity",
                DurableSleepParkWhenAtLeastSeconds = threshold
            }
            : new WorkflowEngineOptions { ReplicaId = "replica-parity" };
        var options = Options.Create(new WorkflowOptions { Engine = engineOptions });
        var states = new WorkflowExecutionStateStore(scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());
        var suspensions = new WorkflowSuspensionService(
            scopeFactory, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance);
        var registry = new WorkflowBlockRegistry([new ReeveWorkflow.Blocks.WaitForDurationBlockFactory()], []);
        var notifier = Substitute.For<Reeve.Application.Automations.IWorkflowExecutionNotifier>();

        var engine = TestWorkflowEngine.Create(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions);
        var resumer = TestWorkflowEngine.Resumer(
            scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier, options,
            runState: states, suspensionService: suspensions, coordinators: engine.Coordinators);
        var waker = new WorkflowSuspensionWaker(
            new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionResumeStore(scopeFactory, Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All),
            resumer, NullLogger.Instance,
            TestWorkflowEngine.Compiler(scopeFactory, registry), new WorkflowSuspensionWakeOptions { Kinds = [WorkflowSuspensionKind.Sleep] });

        return new Wired(db, workflow, engine, waker);
    }

    private static async Task<List<WorkflowExecutionLog>> JournalsAsync(Wired wired)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .Where(log => log.WorkflowId == wired.Workflow.Id).ToListAsync();
    }

    private static async Task<List<WorkflowSuspension>> SleepsAsync(Wired wired)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .Where(row => row.WorkflowId == wired.Workflow.Id).ToListAsync();
    }

    private static Task FireAsync(Wired wired) =>
        wired.Engine.ExecuteAsync(wired.Workflow.Id, fire: null, inputParameters: null);

    [Fact]
    public async Task A_sleep_past_the_threshold_parks_its_run_and_the_waker_carries_it_on()
    {
        var wired = await WireAsync(nameof(A_sleep_past_the_threshold_parks_its_run_and_the_waker_carries_it_on),
            WorkflowMode.Single);

        await FireAsync(wired);

        (await SleepsAsync(wired)).Should().ContainSingle()
            .Which.Status.Should().Be(WorkflowSuspensionStatus.Suspended, "a sleep past the threshold parks its run");
        (await JournalsAsync(wired)).Should().ContainSingle()
            .Which.Status.Should().Be(WorkflowExecutionStatus.Running, "a parked run is not over");

        await Task.Delay(SleepMs + 500);
        await wired.Waker.WakeOnceAsync(CancellationToken.None);

        (await JournalsAsync(wired)).Should().ContainSingle()
            .Which.Status.Should().Be(WorkflowExecutionStatus.Succeeded,
                "woken with the engine's coordinators, a Single sleeper takes its place again and finishes");
        (await SleepsAsync(wired)).Single().Status.Should().Be(WorkflowSuspensionStatus.Resumed);
    }

    [Fact]
    public async Task A_sixty_second_sleep_parks_and_resumes_with_the_default_threshold()
    {
        var wired = await WireAsync(nameof(A_sixty_second_sleep_parks_and_resumes_with_the_default_threshold),
            WorkflowMode.Single, sleepMs: 60_000, parkThresholdSeconds: null);

        await FireAsync(wired);

        var parked = (await SleepsAsync(wired)).Should().ContainSingle()
            .Which;
        parked.Status.Should().Be(WorkflowSuspensionStatus.Suspended);
        parked.TimeoutAtUtc.Should().BeAfter(DateTimeOffset.UtcNow.AddSeconds(55));
        (await JournalsAsync(wired)).Single().Status.Should().Be(WorkflowExecutionStatus.Running);

        wired.Db.ClearBoth();
        await wired.Db.WorkflowStore().WorkflowSuspensions
            .Where(row => row.Id == parked.Id)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.SuspendedAtUtc, DateTimeOffset.UtcNow.AddSeconds(-61))
                .SetProperty(row => row.TimeoutAtUtc, DateTimeOffset.UtcNow.AddSeconds(-1)));
        await wired.Waker.WakeOnceAsync(CancellationToken.None);

        (await JournalsAsync(wired)).Single().Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        (await SleepsAsync(wired)).Single().Status.Should().Be(WorkflowSuspensionStatus.Resumed);
    }

    [Fact]
    public async Task A_Single_fire_beside_a_parked_sleep_is_skipped()
    {
        var wired = await WireAsync(nameof(A_Single_fire_beside_a_parked_sleep_is_skipped), WorkflowMode.Single);
        await FireAsync(wired);

        await FireAsync(wired);

        (await JournalsAsync(wired)).Should().ContainSingle(
            "the parked run still holds Single's one place, as it did while it slept in the process");
        (await SleepsAsync(wired)).Single().Status.Should().Be(WorkflowSuspensionStatus.Suspended);
    }

    [Fact]
    public async Task A_Restart_fire_ends_the_run_parked_on_a_sleep()
    {
        var wired = await WireAsync(nameof(A_Restart_fire_ends_the_run_parked_on_a_sleep), WorkflowMode.Restart);
        await FireAsync(wired);
        var superseded = (await JournalsAsync(wired)).Single();

        await FireAsync(wired);

        (await JournalsAsync(wired)).Single(log => log.Id == superseded.Id).Status
            .Should().Be(WorkflowExecutionStatus.Cancelled, "Restart means the newest fire runs");
        (await SleepsAsync(wired)).Single(row => row.ExecutionLogId == superseded.Id).Status
            .Should().Be(WorkflowSuspensionStatus.Cancelled, "left parked it would wake and walk over its successor");
    }
}
