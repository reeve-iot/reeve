using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowExecutionHistoryRetentionTests
{
    private const int RetentionDays = 90;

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

        await SweepAsync();

        (await CountLogsAsync(expired)).Should().Be(0, "a finished run past the window must be deleted");
        (await CountEntriesAsync(expired)).Should().Be(0, "the cascade must take the log entries with it");
        (await CountStepsAsync(expired)).Should()
            .Be(0, "the cascade must take the recorded steps with it");
    }

    [Fact]
    public async Task Sweep_keeps_a_finished_run_inside_the_window()
    {
        var (workflowId, versionId) = await CreateWorkflowAsync();
        var recent = Guid.NewGuid();

        await SeedRunAsync(recent, workflowId, versionId, WorkflowExecutionStatus.Failed,
            completedAt: factory.Clock.UtcNow.AddDays(-(RetentionDays - 1)));

        await SweepAsync();

        (await CountLogsAsync(recent)).Should().Be(1, "a run inside the retention window is still history the user can read");
    }

    [Fact]
    public async Task Sweep_keeps_an_unfinished_run_however_old_it_is()
    {
        var (workflowId, versionId) = await CreateWorkflowAsync();
        var stillRunning = Guid.NewGuid();

        await SeedRunAsync(stillRunning, workflowId, versionId, WorkflowExecutionStatus.Running,
            completedAt: null, startedAt: factory.Clock.UtcNow.AddDays(-(RetentionDays * 3)));

        await SweepAsync();

        (await CountLogsAsync(stillRunning)).Should().Be(1, "deleting an in-flight run would strand the engine");
    }

    [Fact]
    public async Task Cutoff_follows_the_injected_clock()
    {
        var (workflowId, versionId) = await CreateWorkflowAsync();
        var run = Guid.NewGuid();

        await SeedRunAsync(run, workflowId, versionId, WorkflowExecutionStatus.Succeeded,
            completedAt: factory.Clock.UtcNow.AddDays(-(RetentionDays - 1)));

        await SweepAsync();
        (await CountLogsAsync(run)).Should().Be(1, "the run has not aged out at the current instant");

        try
        {
            factory.Clock.UtcNow = factory.Clock.UtcNow.AddDays(2);
            await SweepAsync();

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

    [Fact]
    public async Task The_sweep_Reeve_registered_clears_the_values_of_a_day_old_run_and_its_detail_still_explains_it()
    {
        var workflowId = await CreateFailingWorkflowAsync();
        await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { InputParameters = new { secret = 41 } });
        var executionId = (await MachineRunProbe.FinishedAsync(factory.Services, workflowId)).ExecutionId;
        var before = await DetailAsync(executionId);
        before.WorkflowVersion.Should().BePositive();
        before.CurrentBlockPath.Should().Be("divide");
        before.FailureReason.Should().NotBeNullOrEmpty();
        var registered = factory.Services.GetServices<IHostedService>()
            .OfType<ReeveWorkflow.History.WorkflowExecutionHistoryRetentionService>()
            .Single();

        try
        {
            factory.Clock.UtcNow = factory.Clock.UtcNow.AddHours(23);
            await registered.RunSweepTickAsync(CancellationToken.None);
            (await ParametersOfAsync(executionId)).Should().ContainKey("secret");

            factory.Clock.UtcNow = factory.Clock.UtcNow.AddHours(2);
            await registered.RunSweepTickAsync(CancellationToken.None);
        }
        finally
        {
            factory.Clock.Reset();
        }

        (await ParametersOfAsync(executionId)).Should().BeEmpty();
        var after = await DetailAsync(executionId);
        after.WorkflowVersion.Should().Be(before.WorkflowVersion);
        after.CurrentBlockPath.Should().Be(before.CurrentBlockPath);
        after.FailureReason.Should().Be(before.FailureReason);
    }

    private async Task<Guid> CreateFailingWorkflowAsync()
    {
        await factory.SeedHouseholdMemberAsync();
        var definition = """{"nodes":[{"id":"in1","blockTypeId":"WorkflowInput","configuration":{},"position":{"x":0,"y":0}},{"id":"divide","blockTypeId":"Math","configuration":{"A":1,"B":0,"Op":"Div"},"position":{"x":0,"y":0}}],"edges":[{"id":"c0","sourceNodeId":"in1","targetNodeId":"divide","mappings":{}}]}""";
        var response = await client.PostAsJsonAsync(
            "/api/workflows",
            new CreateWorkflowRequest(
                "Retention Failing WF", null, SeededWorkflow.WellFormed(definition),
                """[{"name":"secret","type":"Number"}]""", null));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadCreatedWorkflowAsync())!.Id;
    }

    private async Task<WorkflowExecutionStateDetailResponse> DetailAsync(Guid executionId) =>
        (await client.GetFromJsonAsync<WorkflowExecutionStateDetailResponse>(
            $"/api/workflows/executions/{executionId}", JsonSerializerOptions.Web))!;

    private async Task<IReadOnlyDictionary<string, JsonElement>> ParametersOfAsync(Guid executionId)
    {
        using var scope = factory.Services.CreateScope();
        var snapshot = await scope.ServiceProvider.GetRequiredService<IMachineRunStore>().FindAsync(executionId);
        return RunImageSerializer.Deserialize(snapshot!.Image).Parameters;
    }

    private async Task SweepAsync()
    {
        var sweep = new ObservedSweep<ReeveWorkflow.History.WorkflowExecutionHistoryRetentionService>(factory.Services);
        var service = new ReeveWorkflow.History.WorkflowExecutionHistoryRetentionService(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ReeveWorkflow.History.WorkflowRetentionOptions
            {
                ExecutionHistory = new ReeveWorkflow.History.WorkflowExecutionHistoryRetentionOptions
                {
                    RetentionDays = RetentionDays
                }
            }),
            factory.Services.GetRequiredService<ReeveWorkflowClock>(),
            sweep,
            sweep);

        await service.RunSweepTickAsync(CancellationToken.None);

        sweep.ShouldHaveSweptCleanly();
    }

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
