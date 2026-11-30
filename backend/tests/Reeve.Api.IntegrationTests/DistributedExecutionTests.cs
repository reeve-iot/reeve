using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;
using Pm4SummaryResponse = Reeve.Contracts.WorkflowExecutionSummaryResponse;
using Pm4DetailResponse = Reeve.Contracts.WorkflowExecutionStateDetailResponse;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DistributedExecutionTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public DistributedExecutionTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    private async Task<WorkflowResponse> CreateAndSeedWorkflowAsync(string name = "Test WF")
    {
        await factory.SeedHouseholdMemberAsync();
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
                new { id = "delay", blockTypeId = "WaitForDuration", configuration = new { DurationMs = 100 } }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "delay", mappings = Array.Empty<object>() }
            }
        });
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest(name, null, SeededWorkflow.WellFormed(definition), null, null));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadCreatedWorkflowAsync())!;
    }

    private async Task<Guid> SeedRunningExecutionAsync(Guid workflowId, int workflowVersion = 1,
        string variablesJson = "{}", string? ownedByReplicaId = null)
    {
        var stateStore = factory.Services.GetRequiredService<IWorkflowExecutionStateStore>();
        return await stateStore.BeginAsync(workflowId, workflowVersion, variablesJson,
            triggerSource: "IntegrationTest", ownedByReplicaId: ownedByReplicaId);
    }

    [Fact]
    public async Task ListExecutions_returns_seeded_running_row()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Workflow");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);

        var response = await client.GetAsync("api/workflows/executions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = await response.Content.ReadFromJsonAsync<IReadOnlyList<Pm4SummaryResponse>>(JsonOptions);
        rows.Should().NotBeNull();
        rows!.Should().ContainSingle(r => r.ExecutionId == executionId,
            because: "seeded Running row must appear in the list");
        rows!.First(r => r.ExecutionId == executionId).Status.Should().Be("Running");
    }

    [Fact]
    public async Task GetExecution_returns_seeded_row()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Detail Workflow");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);

        var response = await client.GetAsync($"api/workflows/executions/{executionId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<Pm4DetailResponse>(JsonOptions);
        detail.Should().NotBeNull();
        detail!.ExecutionId.Should().Be(executionId);
        detail.WorkflowId.Should().Be(workflow.Id);
        detail.Status.Should().Be("Running");
    }

    [Fact]
    public async Task GetExecution_returns_404_for_unknown_id()
    {
        await factory.SeedHouseholdMemberAsync();
        var response = await client.GetAsync($"api/workflows/executions/{Guid.NewGuid()}");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CancelExecution_transitions_running_to_cancelled()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Cancel Workflow");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);

        var cancelResponse = await client.PostAsync($"api/workflows/executions/{executionId}/cancel", null);
        cancelResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var detailResponse = await client.GetAsync($"api/workflows/executions/{executionId}");
        detailResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await detailResponse.Content.ReadFromJsonAsync<Pm4DetailResponse>(JsonOptions);
        detail!.Status.Should().Be("Cancelled");
    }

    [Fact]
    public async Task CancelExecution_ends_the_sleeps_that_run_parked()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Cancel ends a parked sleep");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);
        var sleep = await SeedParkedSleepAsync(workflow.Id, executionId);

        var cancelResponse = await client.PostAsync($"api/workflows/executions/{executionId}/cancel", null);

        cancelResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var suspensions = factory.Services.GetRequiredService<IWorkflowSuspensionService>();
        (await suspensions.GetByIdAsync(sleep.Id))!.Status.Should().Be(WorkflowSuspensionStatus.Cancelled,
            "nothing else ends a parked sleep, so it would hold its run until its wake time");
    }

    [Fact]
    public async Task CancelExecution_ends_the_journal_of_a_run_parked_on_a_sleep()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Cancel closes the journal");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);
        var sleep = await SeedParkedSleepAsync(workflow.Id, executionId);

        (await client.PostAsync($"api/workflows/executions/{executionId}/cancel", null))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = factory.Services.CreateScope();
        var journal = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore()
            .WorkflowExecutionLogs.AsNoTracking().SingleAsync(log => log.Id == sleep.ExecutionLogId);
        journal.Status.Should().Be(WorkflowExecutionStatus.Cancelled);
    }

    private async Task<string> StatusOfAsync(Guid executionId)
    {
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore();
        return (await store.WorkflowExecutionStates.AsNoTracking()
            .FirstAsync(e => e.ExecutionId == executionId)).Status;
    }

    private async Task ParkAsync(Guid executionId) =>
        await factory.Services.GetRequiredService<IWorkflowExecutionStateStore>().TransitionAsync(new TransitionRequest
        {
            ExecutionId = executionId,
            FromStatus = WorkflowExecutionStateStatus.Running,
            ToStatus = WorkflowExecutionStateStatus.Suspended,
            CurrentBlockPath = "delay",
            VariablesJson = "{}"
        });

    private async Task<WorkflowSuspension> SeedParkedSleepAsync(Guid workflowId, Guid executionId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
        var versionId = (await db.WorkflowStore().Workflows
            .AsNoTracking()
            .FirstAsync(w => w.Id == workflowId)).CurrentVersionId!.Value;
        var executionLogId = Guid.NewGuid();
        db.WorkflowStore().WorkflowExecutionLogs.Add(new WorkflowExecutionLog(
            executionLogId, null, workflowId, versionId, null,
            WorkflowExecutionStatus.Running, DateTimeOffset.UtcNow, 1));
        await db.SaveBothAsync();

        return await factory.Services.GetRequiredService<IWorkflowSuspensionService>().SuspendAsync(new SuspendRequest
        {
            ExecutionLogId = executionLogId,
            WorkflowId = workflowId,
            BlockId = "delay",
            Kind = WorkflowSuspensionKind.Sleep,
            ConfigJson = """{"durationMs":600000}""",
            StatePayloadJson = JsonSerializer.Serialize(new WorkflowSuspensionStatePayload
            {
                VariablesJson = "{}",
                PreviousOutputsJson = "{}",
                TriggerEnvelopeJson = "{}",
                ExecutionStateId = executionId
            }, WorkflowGraphHelpers.JsonOptions),
            SuspendedAtUtc = DateTimeOffset.UtcNow,
            TimeoutAtUtc = DateTimeOffset.UtcNow.AddMinutes(10)
        });
    }

    [Fact]
    public async Task CancelExecution_returns_409_for_already_terminal_row()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Terminal Conflict");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);

        var first = await client.PostAsync($"api/workflows/executions/{executionId}/cancel", null);
        first.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var second = await client.PostAsync($"api/workflows/executions/{executionId}/cancel", null);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task CancelExecution_returns_404_for_unknown_execution()
    {
        await factory.SeedHouseholdMemberAsync();
        var response = await client.PostAsync($"api/workflows/executions/{Guid.NewGuid()}/cancel", null);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteWorkflow_with_running_execution_returns_409()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Delete Conflict");
        await SeedRunningExecutionAsync(workflow.Id);

        var deleteResponse = await client.DeleteAsync($"api/workflows/{workflow.Id}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Conflict,
            because: "ON DELETE RESTRICT: cannot delete a workflow with in-flight executions");
    }

    [Fact]
    public async Task DeleteWorkflow_with_parked_run_returns_409_and_keeps_the_run()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Delete Conflict While Parked");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);
        await ParkAsync(executionId);
        var sleep = await SeedParkedSleepAsync(workflow.Id, executionId);

        var finished = await SeedRunningExecutionAsync(workflow.Id);
        await factory.Services.GetRequiredService<IWorkflowExecutionStateStore>()
            .CompleteAsync(finished, WorkflowExecutionStateStatus.Completed);

        (await StatusOfAsync(executionId)).Should().Be(nameof(WorkflowExecutionStateStatus.Suspended));

        var deleteResponse = await client.DeleteAsync($"api/workflows/{workflow.Id}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "a run parked on a sleep is not finished: Suspended is one of the editor's non-terminal statuses");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var store = db.WorkflowStore();
        (await store.WorkflowSuspensions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sleep.Id))
            .Should().NotBeNull("the sleep that would wake this run must survive a refused delete");
        (await store.WorkflowExecutionStates.AsNoTracking().FirstOrDefaultAsync(e => e.ExecutionId == executionId))
            .Should().NotBeNull();
        (await store.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workflow.Id))
            .Should().NotBeNull();
        (await store.WorkflowExecutionStates.AsNoTracking().FirstOrDefaultAsync(e => e.ExecutionId == finished))
            .Should().NotBeNull("the purge that ran before the refusal is rolled back with it, so nothing is lost");
    }

    [Fact]
    public async Task DeleteWorkflow_with_a_finished_run_succeeds_and_takes_its_leftover_sleep()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Delete While Finished");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);
        var sleep = await SeedParkedSleepAsync(workflow.Id, executionId);
        await factory.Services.GetRequiredService<IWorkflowExecutionStateStore>()
            .CompleteAsync(executionId, WorkflowExecutionStateStatus.Completed);

        var deleteResponse = await client.DeleteAsync($"api/workflows/{workflow.Id}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore();
        (await store.WorkflowSuspensions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sleep.Id))
            .Should().BeNull("a sleep whose run is over goes with the workflow");
    }

    [Fact]
    public async Task ListExecutions_returns_403_without_audit_view()
    {
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.AuditView);
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/workflows/executions");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "GET /api/workflows/executions (admin-all-user view) requires audit.view, not just automations.manage");
    }

    [Fact]
    public async Task CancelExecution_returns_403_without_home_manage()
    {
        var workflow = await CreateAndSeedWorkflowAsync("RBAC Cancel Workflow");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        var cancelResponse = await client.PostAsync($"api/workflows/executions/{executionId}/cancel", null);

        cancelResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_owner_lists_and_cancels_a_live_run_of_their_workflow_without_administrator_permissions_and_may_then_delete_it()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Owner cancels a parked run");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.AuditView);

        var refusedDelete = await client.DeleteAsync($"api/workflows/{workflow.Id}");
        var listed = await client.GetFromJsonAsync<Reeve.Contracts.WorkflowActiveRunsResponse>($"api/workflows/{workflow.Id}/active-runs", JsonOptions);
        var cancel = await client.PostAsync($"api/workflows/{workflow.Id}/active-runs/{executionId}/cancel", null);
        var listedAfter = await client.GetFromJsonAsync<Reeve.Contracts.WorkflowActiveRunsResponse>($"api/workflows/{workflow.Id}/active-runs", JsonOptions);
        var delete = await client.DeleteAsync($"api/workflows/{workflow.Id}");

        refusedDelete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        listed!.Runs.Select(run => run.ExecutionId).Should().Equal(executionId);
        listed.MoreRunning.Should().BeFalse();
        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);
        listedAfter!.Runs.Should().BeEmpty();
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Another_user_can_neither_list_nor_cancel_the_runs_of_a_workflow_they_do_not_own()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Someone else's run");
        var executionId = await SeedRunningExecutionAsync(workflow.Id);
        var otherWorkflow = await CreateAndSeedWorkflowAsync("Owner's other workflow");
        TestAuthHandler.UserId = Guid.NewGuid();

        var list = await client.GetAsync($"api/workflows/{workflow.Id}/active-runs");
        var cancel = await client.PostAsync($"api/workflows/{workflow.Id}/active-runs/{executionId}/cancel", null);
        TestAuthHandler.UserId = defaultUserId;
        var throughOtherWorkflow = await client.PostAsync($"api/workflows/{otherWorkflow.Id}/active-runs/{executionId}/cancel", null);

        list.StatusCode.Should().Be(HttpStatusCode.NotFound);
        cancel.StatusCode.Should().Be(HttpStatusCode.NotFound);
        throughOtherWorkflow.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var stateStore = factory.Services.GetRequiredService<IWorkflowExecutionStateStore>();
        (await stateStore.GetByIdAsync(executionId))!.Status.Should().Be(WorkflowExecutionStateStatus.Running);
    }

    [Fact]
    public async Task Variables_content_is_never_logged()
    {
        const string marker = "PMI4-VAR-MARKER-7f3a";
        var workflow = await CreateAndSeedWorkflowAsync("Log Leak");
        var variablesJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            { "sensitiveValue", marker }
        });
        var executionId = await SeedRunningExecutionAsync(workflow.Id, variablesJson: variablesJson);

        var capturedLogs = new ConcurrentQueue<string>();

        using var logCapturingFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(
                    new CapturingLoggerProvider(msg => capturedLogs.Enqueue(msg)));
            });
        });
        using var logCapturingClient = logCapturingFactory.CreateClient();

        var testUserId = TestAuthHandler.UserId;
        TestAuthHandler.UserId = testUserId;

        var detailResponse = await logCapturingClient.GetAsync($"api/workflows/executions/{executionId}");
        detailResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        await logCapturingClient.PostAsync($"api/workflows/executions/{executionId}/cancel", null);

        var allLogs = capturedLogs.ToArray();
        allLogs.Should().NotContain(line => line.Contains(marker),
            because: $"Variables content (marker: '{marker}') MUST NOT appear in any log output");
    }

    [Fact]
    public async Task ListExecutions_filters_by_status()
    {
        var workflow = await CreateAndSeedWorkflowAsync("Filter Status WF");
        var runningId = await SeedRunningExecutionAsync(workflow.Id);

        var cancelledId = await SeedRunningExecutionAsync(workflow.Id);
        await client.PostAsync($"api/workflows/executions/{cancelledId}/cancel", null);

        var runningOnly = await client.GetAsync("api/workflows/executions?status=Running");
        runningOnly.StatusCode.Should().Be(HttpStatusCode.OK);
        var runningRows = await runningOnly.Content.ReadFromJsonAsync<IReadOnlyList<Pm4SummaryResponse>>(JsonOptions);
        runningRows!.Should().NotBeEmpty().And.AllSatisfy(r => r.Status.Should().Be("Running"));
        runningRows.Should().Contain(r => r.ExecutionId == runningId);
        runningRows.Should().NotContain(r => r.ExecutionId == cancelledId);
    }

    [Fact]
    public async Task ListExecutions_returns_400_for_invalid_status()
    {
        await factory.SeedHouseholdMemberAsync();
        var response = await client.GetAsync("api/workflows/executions?status=NotAStatus");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed class CapturingLoggerProvider(Action<string> sink) : ILoggerProvider
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) =>
            new CapturingLogger(sink);

        public void Dispose() { }

        private sealed class CapturingLogger(Action<string> sink) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(
                Microsoft.Extensions.Logging.LogLevel logLevel,
                Microsoft.Extensions.Logging.EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var msg = formatter(state, exception);
                if (!string.IsNullOrEmpty(msg))
                    sink(msg);
            }
        }
    }
}
