using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowExecutionHistoryRetentionTests
{
    private const int RetentionDays = 90;

    private static readonly TimeSpan ServingBound = TimeSpan.FromMinutes(3);

    private readonly RecordingLogger<ReeveWorkflow.History.WorkflowExecutionHistoryRetentionService> log = new();
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowExecutionHistoryRetentionTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Sweep_deletes_a_finished_run_past_the_window_with_its_entries_and_node_steps()
    {
        var (workflowId, versionId) = await CreateWorkflowAsync();
        var expired = Guid.NewGuid();

        await SeedRunAsync(expired, workflowId, versionId, WorkflowExecutionStatus.Succeeded,
            completedAt: factory.Clock.UtcNow.AddDays(-(RetentionDays + 1)));

        (await CountEntriesAsync(expired)).Should().Be(1, "the run's log entry must exist before the sweep");
        (await CountStepsAsync(expired)).Should().Be(1, "the run's node step must exist before the sweep");

        await BuildService().RunSweepTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await CountLogsAsync(expired)).Should().Be(0, "a finished run past the window must be deleted");
        (await CountEntriesAsync(expired)).Should().Be(0, "the cascade must take the log entries with it");
        (await CountStepsAsync(expired)).Should()
            .Be(0, "the cascade must take the execution_node_log hypertable rows with it");
    }

    [Fact]
    public async Task Sweep_keeps_a_finished_run_inside_the_window()
    {
        var (workflowId, versionId) = await CreateWorkflowAsync();
        var recent = Guid.NewGuid();

        await SeedRunAsync(recent, workflowId, versionId, WorkflowExecutionStatus.Failed,
            completedAt: factory.Clock.UtcNow.AddDays(-(RetentionDays - 1)));

        await BuildService().RunSweepTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await CountLogsAsync(recent)).Should().Be(1, "a run inside the retention window is still history the user can read");
    }

    [Fact]
    public async Task Sweep_keeps_an_unfinished_run_however_old_it_is()
    {
        var (workflowId, versionId) = await CreateWorkflowAsync();
        var stillRunning = Guid.NewGuid();

        await SeedRunAsync(stillRunning, workflowId, versionId, WorkflowExecutionStatus.Running,
            completedAt: null, startedAt: factory.Clock.UtcNow.AddDays(-(RetentionDays * 3)));

        await BuildService().RunSweepTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await CountLogsAsync(stillRunning)).Should().Be(1, "deleting an in-flight run would strand the engine");
    }

    [Fact]
    public async Task Sweep_deletes_terminal_execution_state_rows_but_keeps_suspended_ones()
    {
        var (workflowId, _) = await CreateWorkflowAsync();
        var completed = Guid.NewGuid();
        var suspended = Guid.NewGuid();
        var aged = factory.Clock.UtcNow.AddDays(-(RetentionDays + 1));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.WorkflowStore().WorkflowExecutionStates.Add(
                new WorkflowExecutionState(completed, workflowId, 1, "Completed", "{}", "manual", null, aged));
            db.WorkflowStore().WorkflowExecutionStates.Add(
                new WorkflowExecutionState(suspended, workflowId, 1, "Suspended", "{}", "manual", null, aged));
            await db.SaveBothAsync();
        }

        await BuildService().RunSweepTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await verifyDb.WorkflowStore().WorkflowExecutionStates.CountAsync(s => s.ExecutionId == completed)).Should()
            .Be(0, "a terminal state row past the window is history");
        (await verifyDb.WorkflowStore().WorkflowExecutionStates.CountAsync(s => s.ExecutionId == suspended)).Should()
            .Be(1, "a suspended run is still resumable — it is not history yet");
    }

    [Fact]
    public async Task Cutoff_follows_the_injected_clock()
    {
        var (workflowId, versionId) = await CreateWorkflowAsync();
        var run = Guid.NewGuid();

        await SeedRunAsync(run, workflowId, versionId, WorkflowExecutionStatus.Succeeded,
            completedAt: factory.Clock.UtcNow.AddDays(-(RetentionDays - 1)));

        await BuildService().RunSweepTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();
        (await CountLogsAsync(run)).Should().Be(1, "the run has not aged out at the current instant");

        try
        {
            factory.Clock.UtcNow = factory.Clock.UtcNow.AddDays(2);
            await BuildService().RunSweepTickAsync(CancellationToken.None);
            log.ShouldHaveLoggedNoWarningsOrErrors();

            (await CountLogsAsync(run)).Should()
                .Be(0, "the cutoff must be derived from ISystemClock, not from ambient wall-clock time");
        }
        finally
        {
            factory.Clock.Reset();
        }
    }

    [Fact]
    public async Task The_sweep_Reeve_registered_reads_Reeves_clock()
    {
        var (workflowId, versionId) = await CreateWorkflowAsync();
        var run = Guid.NewGuid();
        var control = Guid.NewGuid();

        var registered = factory.Services.GetServices<IHostedService>()
            .OfType<ReeveWorkflow.History.WorkflowExecutionHistoryRetentionService>()
            .Single();

        try
        {
            factory.Clock.UtcNow = DateTimeOffset.UtcNow.AddYears(-5);
            await SeedRunAsync(run, workflowId, versionId, WorkflowExecutionStatus.Succeeded,
                completedAt: factory.Clock.UtcNow.AddDays(-1));
            await SeedRunAsync(control, workflowId, versionId, WorkflowExecutionStatus.Succeeded,
                completedAt: factory.Clock.UtcNow.AddDays(-(RetentionDays + 1)));
            await ReplicaPhases.WaitForPhaseAsync(factory.Services, ReplicaPhase.Serving, ServingBound);

            await registered.RunSweepTickAsync(CancellationToken.None);

            (await CountLogsAsync(control)).Should()
                .Be(0, "the registered sweep must have run and deleted the expired control run");
            (await CountLogsAsync(run)).Should()
                .Be(1, "the registered sweep must read the clock Reeve owns, not TimeProvider.System");
        }
        finally
        {
            factory.Clock.Reset();
        }
    }

    private ReeveWorkflow.History.WorkflowExecutionHistoryRetentionService BuildService()
        => new(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ReeveWorkflow.History.WorkflowRetentionOptions
            {
                ExecutionHistory = new ReeveWorkflow.History.WorkflowExecutionHistoryRetentionOptions
                {
                    RetentionDays = RetentionDays
                }
            }),
            factory.Services.GetRequiredService<ReeveWorkflowClock>(),
            new SingleReplicaLeaderGate(),
            log);

    private async Task<(Guid WorkflowId, Guid VersionId)> CreateWorkflowAsync()
    {
        await factory.SeedHouseholdMemberAsync();
        var definition = """{"nodes":[{"id":"in1","blockTypeId":"WorkflowInput","configuration":{},"position":{"x":0,"y":0}},{"id":"n1","blockTypeId":"Math","configuration":{"A":1,"B":2,"Op":"Add"},"position":{"x":0,"y":0}}],"edges":[{"id":"c0","sourceNodeId":"in1","targetNodeId":"n1","mappings":{}}]}""";
        var response = await client.PostAsJsonAsync(
            "/api/workflows",
            new CreateWorkflowRequest("Retention Test WF", null, SeededWorkflow.WellFormed(definition), null, null));
        response.EnsureSuccessStatusCode();
        var workflow = await response.Content.ReadCreatedWorkflowAsync();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var versionId = await db.WorkflowStore().WorkflowVersions
            .Where(v => v.WorkflowId == workflow!.Id)
            .Select(v => v.Id)
            .FirstAsync();
        return (workflow!.Id, versionId);
    }

    private async Task SeedRunAsync(
        Guid logId,
        Guid workflowId,
        Guid versionId,
        WorkflowExecutionStatus status,
        DateTimeOffset? completedAt,
        DateTimeOffset? startedAt = null)
    {
        var start = startedAt ?? completedAt!.Value.AddMinutes(-1);
        var log = new WorkflowExecutionLog(logId, null, workflowId, versionId, null, status, start);
        if (completedAt is not null)
        {
            log.Complete(status, completedAt.Value);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        db.WorkflowStore().WorkflowExecutionLogEntries.Add(new WorkflowExecutionLogEntry(
            Guid.NewGuid(), logId, "n1", "log", LogEntryLevel.Info, "hi", null, null, null, start));
        db.WorkflowStore().WorkflowExecutionSteps.Add(new WorkflowExecutionStep(
            Guid.NewGuid(), logId, "n1", "log", start, start.AddMilliseconds(5), 5,
            WorkflowExecutionStepStatus.Succeeded, 0, null, null, null, null));
        await db.SaveBothAsync();
    }

    private async Task<int> CountLogsAsync(Guid logId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionLogs.CountAsync(l => l.Id == logId);
    }

    private async Task<int> CountEntriesAsync(Guid logId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionLogEntries.CountAsync(e => e.ExecutionLogId == logId);
    }

    private async Task<int> CountStepsAsync(Guid logId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionSteps.CountAsync(s => s.ExecutionLogId == logId);
    }
}
