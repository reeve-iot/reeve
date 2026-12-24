using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Api.IntegrationTests.Automations;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowExecutionsApiTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowExecutionsApiTests(ReeveApiFactory factory)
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

    [Fact]
    public async Task A_parked_run_is_listed_and_read_as_suspended()
    {
        var workflow = await CreateWaitingWorkflowAsync("Parked");
        var executionId = await StartParkedAsync(workflow);

        var rows = await ListAsync("api/workflows/executions");
        var detail = await DetailAsync(executionId);

        rows.Should().ContainSingle(row => row.ExecutionId == executionId).Which.Status.Should().Be("Suspended");
        detail.WorkflowId.Should().Be(workflow);
        detail.Status.Should().Be("Suspended");
        detail.CompletedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task The_detail_of_a_finished_run_shows_its_end_and_names_no_replica()
    {
        var workflow = await CreateAsync("Finished", new { id = "math", blockTypeId = "Math", configuration = new { A = 1, B = 2, Op = "Add" } });
        (await client.PostAsJsonAsync($"api/workflows/{workflow}/execute", new { })).EnsureSuccessStatusCode();
        var executionId = (await MachineRunProbe.FinishedAsync(factory.Services, workflow)).ExecutionId;

        var response = await client.GetAsync($"api/workflows/executions/{executionId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("status").GetString().Should().Be("Completed");
        body.RootElement.GetProperty("completedAtUtc").GetDateTimeOffset()
            .Should().BeOnOrAfter(body.RootElement.GetProperty("startedAtUtc").GetDateTimeOffset());
        body.RootElement.TryGetProperty("ownedByReplicaId", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetExecution_returns_404_for_unknown_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"api/workflows/executions/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Cancelling_a_parked_run_ends_it_and_its_history()
    {
        var workflow = await CreateWaitingWorkflowAsync("Cancel");
        var executionId = await StartParkedAsync(workflow);

        var response = await client.PostAsync($"api/workflows/executions/{executionId}/cancel", null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await MachineRunProbe.FinishedAsync(factory.Services, workflow)).Outcome.Should().Be("Cancelled");
        (await DetailAsync(executionId)).Status.Should().Be("Cancelled");
        (await MachineRunProbe.HistoryAsync(factory.Services, executionId)).Status.ToString().Should().Be("Cancelled");
    }

    [Fact]
    public async Task CancelExecution_returns_409_for_a_run_that_already_ended()
    {
        var workflow = await CreateWaitingWorkflowAsync("Terminal Conflict");
        var executionId = await StartParkedAsync(workflow);
        (await client.PostAsync($"api/workflows/executions/{executionId}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await MachineRunProbe.FinishedAsync(factory.Services, workflow);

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
    public async Task A_workflow_with_a_parked_run_cannot_be_deleted_until_the_run_ended()
    {
        var workflow = await CreateWaitingWorkflowAsync("Delete");
        var executionId = await StartParkedAsync(workflow);

        var refused = await client.DeleteAsync($"api/workflows/{workflow}");

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await DetailAsync(executionId)).Status.Should().Be("Suspended", "a refused delete leaves the run");
        (await client.PostAsync($"api/workflows/executions/{executionId}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await MachineRunProbe.FinishedAsync(factory.Services, workflow);
        (await client.DeleteAsync($"api/workflows/{workflow}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task ListExecutions_returns_403_without_audit_view()
    {
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.AuditView);
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/workflows/executions");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the admin view across users requires audit.view, not only automations.manage");
    }

    [Fact]
    public async Task CancelExecution_returns_403_without_home_manage()
    {
        var workflow = await CreateWaitingWorkflowAsync("RBAC Cancel");
        var executionId = await StartParkedAsync(workflow);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        var response = await client.PostAsync($"api/workflows/executions/{executionId}/cancel", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_owner_lists_and_cancels_a_live_run_without_administrator_permissions_and_may_then_delete_the_workflow()
    {
        var workflow = await CreateWaitingWorkflowAsync("Owner cancels");
        var executionId = await StartParkedAsync(workflow);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.AuditView);

        var listed = await client.GetFromJsonAsync<WorkflowActiveRunsResponse>($"api/workflows/{workflow}/active-runs", JsonOptions);
        var cancel = await client.PostAsync($"api/workflows/{workflow}/active-runs/{executionId}/cancel", null);
        await MachineRunProbe.FinishedAsync(factory.Services, workflow);
        var listedAfter = await client.GetFromJsonAsync<WorkflowActiveRunsResponse>($"api/workflows/{workflow}/active-runs", JsonOptions);
        var delete = await client.DeleteAsync($"api/workflows/{workflow}");

        listed!.Runs.Select(run => run.ExecutionId).Should().Equal(executionId);
        listed.MoreRunning.Should().BeFalse();
        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);
        listedAfter!.Runs.Should().BeEmpty();
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Another_user_can_neither_list_nor_cancel_the_runs_of_a_workflow_they_do_not_own()
    {
        var workflow = await CreateWaitingWorkflowAsync("Someone else's run");
        var executionId = await StartParkedAsync(workflow);
        var otherWorkflow = await CreateWaitingWorkflowAsync("Owner's other workflow");
        TestAuthHandler.UserId = Guid.NewGuid();

        var list = await client.GetAsync($"api/workflows/{workflow}/active-runs");
        var cancel = await client.PostAsync($"api/workflows/{workflow}/active-runs/{executionId}/cancel", null);
        TestAuthHandler.UserId = defaultUserId;
        var throughOtherWorkflow = await client.PostAsync($"api/workflows/{otherWorkflow}/active-runs/{executionId}/cancel", null);

        list.StatusCode.Should().Be(HttpStatusCode.NotFound);
        cancel.StatusCode.Should().Be(HttpStatusCode.NotFound);
        throughOtherWorkflow.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await DetailAsync(executionId)).Status.Should().Be("Suspended");
    }

    [Fact]
    public async Task Reading_and_cancelling_a_run_logs_none_of_its_arguments()
    {
        const string marker = "PMI4-VAR-MARKER-7f3a";
        var workflow = await CreateWaitingWorkflowAsync("Log Leak");
        CapturedLogEvents capture = null!;
        using var logCapturingFactory = factory.WithWebHostBuilder(builder => capture = CapturedLogEvents.Attach(builder));
        using var logCapturingClient = logCapturingFactory.CreateClient();

        (await client.PostAsJsonAsync(
            $"api/workflows/{workflow}/execute", new { inputParameters = new { sensitiveValue = marker } })).EnsureSuccessStatusCode();
        var executionId = (await MachineRunProbe.ParkedAsync(factory.Services, workflow)).ExecutionId;
        var detail = await logCapturingClient.GetAsync($"api/workflows/executions/{executionId}");
        var cancel = await logCapturingClient.PostAsync($"api/workflows/executions/{executionId}/cancel", null);

        detail.StatusCode.Should().Be(HttpStatusCode.OK);
        cancel.StatusCode.Should().Be(HttpStatusCode.NoContent);
        capture.Lines.Should().Contain(line => line.Contains("GET") && line.Contains($"api/workflows/executions/{executionId}"),
            "the capture must see the log lines of the requests, otherwise the absence check proves nothing");
        capture.Lines.Should().Contain(line => line.Contains("POST") && line.Contains($"api/workflows/executions/{executionId}/cancel"),
            "the capture must see the log lines of the requests, otherwise the absence check proves nothing");
        capture.Lines.Should().NotContain(line => line.Contains(marker));
    }

    [Fact]
    public async Task ListExecutions_filters_by_status()
    {
        var workflow = await CreateWaitingWorkflowAsync("Filter Status");
        var suspended = await StartParkedAsync(workflow);
        (await client.PostAsJsonAsync($"api/workflows/{workflow}/execute", new { })).EnsureSuccessStatusCode();
        var cancelled = (await ListAsync("api/workflows/executions")).Single(row => row.ExecutionId != suspended).ExecutionId;
        (await client.PostAsync($"api/workflows/executions/{cancelled}/cancel", null)).EnsureSuccessStatusCode();

        var suspendedOnly = await ListAsync("api/workflows/executions?status=Suspended");
        var cancelledOnly = await ListAsync("api/workflows/executions?status=Cancelled");

        suspendedOnly.Select(row => row.ExecutionId).Should().Equal(suspended);
        cancelledOnly.Select(row => row.ExecutionId).Should().Equal(cancelled);
    }

    [Fact]
    public async Task ListExecutions_returns_400_for_invalid_status()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/workflows/executions?status=NotAStatus");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<Guid> CreateWaitingWorkflowAsync(string name)
    {
        await factory.SeedHouseholdMemberAsync();
        var trigger = await WaitableTriggerSeed.CreateAsync(client);
        return await CreateAsync(name, new { id = "wait", blockTypeId = "WaitForTrigger", configuration = new { TriggerIds = trigger, TimeoutSeconds = 86_400 } });
    }

    private async Task<Guid> CreateAsync<T>(string name, T block) where T : class
    {
        await factory.SeedHouseholdMemberAsync();
        var blockId = (string)typeof(T).GetProperty("id")!.GetValue(block)!;
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } }, block },
            edges = new object[] { new { id = "c0", sourceNodeId = "in1", targetNodeId = blockId, mappings = new { } } },
        });
        var response = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest(
            name, null, SeededWorkflow.WellFormed(definition), """[{"name":"sensitiveValue","type":"String"}]""", null,
            Mode: "Parallel", MaxConcurrentRuns: 10));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var created = (await response.Content.ReadCreatedWorkflowAsync())!;
        created.CurrentVersionId.Should().NotBeNull("the fixture must compile, or the workflow is a draft that never runs");
        return created.Id;
    }

    private async Task<Guid> StartParkedAsync(Guid workflowId)
    {
        var response = await client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await MachineRunProbe.ParkedAsync(factory.Services, workflowId)).ExecutionId;
    }

    private async Task<IReadOnlyList<WorkflowExecutionSummaryResponse>> ListAsync(string url) =>
        (await client.GetFromJsonAsync<IReadOnlyList<WorkflowExecutionSummaryResponse>>(url, JsonOptions))!;

    private async Task<WorkflowExecutionStateDetailResponse> DetailAsync(Guid executionId) =>
        (await client.GetFromJsonAsync<WorkflowExecutionStateDetailResponse>($"api/workflows/executions/{executionId}", JsonOptions))!;
}
