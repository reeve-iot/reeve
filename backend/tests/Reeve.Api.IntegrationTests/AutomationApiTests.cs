using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence.SeedData;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

using ReeveWorkflow.Abstractions;
using WorkflowImportValidationResult = Reeve.Contracts.WorkflowImportValidationResult;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AutomationApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public AutomationApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task Workflows_CRUD_Operations_Succeed()
    {
        await factory.SeedHouseholdMemberAsync();
        var createRequest = new CreateWorkflowRequest("Test WF", "Desc", SeededWorkflow.StartOnly, null, null);

        var createResponse = await client.PostAsJsonAsync("api/workflows", createRequest);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadCreatedWorkflowAsync();
        created!.Name.Should().Be("Test WF");

        var getResponse = await client.GetAsync($"api/workflows/{created.Id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var fetched = await getResponse.Content.ReadFromJsonAsync<WorkflowResponse>();
        fetched!.Id.Should().Be(created.Id);

        var updateRequest = new UpdateWorkflowRequest("Updated WF", "New Desc", """{"nodes":[{"id":"in","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"out","blockTypeId":"WorkflowOutput","position":{"x":200,"y":0},"configuration":{}}],"edges":[{"id":"e1","sourceNodeId":"in","targetNodeId":"out","mappings":{}}]}""", null, null);
        var updateResponse = await client.PutAsJsonAsync($"api/workflows/{created.Id}", updateRequest);
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await updateResponse.Content.ReadFromJsonAsync<UpdateWorkflowResponse>();
        updated!.Workflow.Name.Should().Be("Updated WF");

        var deleteResponse = await client.DeleteAsync($"api/workflows/{created.Id}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getAfterDeleteResponse = await client.GetAsync($"api/workflows/{created.Id}");
        getAfterDeleteResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Automations_CRUD_Operations_Succeed()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("WF for Auto", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();

        var createRequest = new CreateAutomationRequest("My Auto", "Desc", workflow!.Id, null, Array.Empty<CreateAutomationTriggerRequest>());

        var createResponse = await client.PostAsJsonAsync("api/automations", createRequest);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<AutomationResponse>();
        created!.Name.Should().Be("My Auto");

        var updateRequest = new UpdateAutomationRequest("Updated Auto", "New Desc", workflow.Id, null);
        var updateResponse = await client.PutAsJsonAsync($"api/automations/{created.Id}", updateRequest);
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await updateResponse.Content.ReadFromJsonAsync<AutomationResponse>();
        updated!.Name.Should().Be("Updated Auto");

        var enabledResponse = await client.PutAsJsonAsync($"api/automations/{created.Id}/enabled", new SetEnabledRequest(false));
        enabledResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var disabledAuto = await enabledResponse.Content.ReadFromJsonAsync<AutomationResponse>();
        disabledAuto!.IsEnabled.Should().BeFalse();

        var deleteResponse = await client.DeleteAsync($"api/automations/{created.Id}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GetWorkflows_returns_empty_list_when_none_exist()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/workflows");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var workflows = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<WorkflowSummaryResponse>>();
        workflows.Should().NotBeNull();
        workflows.Should().BeEmpty();
    }

    [Fact]
    public async Task GetWorkflow_returns_404_for_nonexistent_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"api/workflows/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteWorkflow_returns_404_for_nonexistent_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.DeleteAsync($"api/workflows/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteWorkflow_returns_409_when_workflow_in_use_by_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("WF In Use", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();

        await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest("Using Auto", null, workflow!.Id, null, Array.Empty<CreateAutomationTriggerRequest>()));

        var deleteResponse = await client.DeleteAsync($"api/workflows/{workflow.Id}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task GetAutomations_returns_empty_list_when_none_exist()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/automations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var automations = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<AutomationSummaryResponse>>();
        automations.Should().NotBeNull();
        automations.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAutomations_returns_created_automations()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("WF List", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();
        await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest("Listed Auto", null, workflow!.Id, null, Array.Empty<CreateAutomationTriggerRequest>()));

        var response = await client.GetAsync("api/automations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var automations = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<AutomationSummaryResponse>>();
        automations.Should().NotBeNull();
        automations!.Should().Contain(a => a.Name == "Listed Auto");
    }

    [Fact]
    public async Task GetAutomation_returns_404_for_nonexistent_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"api/automations/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CreateAutomation_returns_404_for_nonexistent_workflow()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsJsonAsync("api/automations",
            new CreateAutomationRequest("Bad Auto", null, Guid.NewGuid(), null, Array.Empty<CreateAutomationTriggerRequest>()));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UpdateAutomation_returns_404_for_nonexistent_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("WF", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();

        var response = await client.PutAsJsonAsync($"api/automations/{Guid.NewGuid()}",
            new UpdateAutomationRequest("X", null, workflow!.Id, null));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteAutomation_returns_404_for_nonexistent_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.DeleteAsync($"api/automations/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SetEnabled_returns_404_for_nonexistent_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PutAsJsonAsync($"api/automations/{Guid.NewGuid()}/enabled", new SetEnabledRequest(true));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SetDebugMode_sets_debug_mode_on_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("WF Debug", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();
        var createResponse = await client.PostAsJsonAsync("api/automations",
            new CreateAutomationRequest("Debug Auto", null, workflow!.Id, null, Array.Empty<CreateAutomationTriggerRequest>()));
        var created = await createResponse.Content.ReadFromJsonAsync<AutomationResponse>();

        var response = await client.PutAsJsonAsync($"api/automations/{created!.Id}/debug", new SetDebugModeRequest(true));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<AutomationResponse>();
        result!.IsDebugMode.Should().BeTrue();
    }

    [Fact]
    public async Task SetDebugMode_returns_404_for_nonexistent_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PutAsJsonAsync($"api/automations/{Guid.NewGuid()}/debug", new SetDebugModeRequest(false));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AddTrigger_and_DeleteTrigger_succeed()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("WF Trigger", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();
        var createResponse = await client.PostAsJsonAsync("api/automations",
            new CreateAutomationRequest("Trigger Auto", null, workflow!.Id, null, Array.Empty<CreateAutomationTriggerRequest>()));
        var automation = await createResponse.Content.ReadFromJsonAsync<AutomationResponse>();

        var addTriggerRequest = new CreateAutomationTriggerRequest("Cron", "{\"cronExpression\":\"0 * * * *\"}");
        var addResponse = await client.PostAsJsonAsync($"api/automations/{automation!.Id}/triggers", addTriggerRequest);

        addResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var trigger = await addResponse.Content.ReadFromJsonAsync<AutomationTriggerResponse>();
        trigger.Should().NotBeNull();
        trigger!.TriggerTypeId.Should().Be("Cron");

        var deleteResponse = await client.DeleteAsync($"api/automations/{automation.Id}/triggers/{trigger.Id}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task AddTrigger_refuses_a_watch_list_longer_than_the_editor_allows()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("WF Plates", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();
        var createResponse = await client.PostAsJsonAsync("api/automations",
            new CreateAutomationRequest("Plate Auto", null, workflow!.Id, null, Array.Empty<CreateAutomationTriggerRequest>()));
        var automation = await createResponse.Content.ReadFromJsonAsync<AutomationResponse>();

        var instanceId = await factory.CreatePluginInstanceAsync("fake-camera", "Fake Camera");
        var cameraId = await factory.CreateLogicalDeviceAsync("Camera", "Gate", null, instanceId, "camera-plates");

        var refused = await client.PostAsJsonAsync($"api/automations/{automation!.Id}/triggers",
            new CreateAutomationTriggerRequest("CameraPlateRecognized", PlateConfig(cameraId, PlateList.MaxPlates + 1)));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var accepted = await client.PostAsJsonAsync($"api/automations/{automation.Id}/triggers",
            new CreateAutomationTriggerRequest("CameraPlateRecognized", PlateConfig(cameraId, PlateList.MaxPlates)));

        accepted.StatusCode.Should().Be(HttpStatusCode.Created, "the cap itself is a list the editor opens");
    }

    private static string PlateConfig(Guid cameraId, int plateCount) => JsonSerializer.Serialize(new
    {
        deviceId = cameraId.ToString(),
        matchMode = "inList",
        plates = string.Join("\n", Enumerable.Range(0, plateCount).Select(i => $"WX{i:D5}")),
    });

    [Fact]
    public async Task AddTrigger_returns_404_for_nonexistent_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsJsonAsync($"api/automations/{Guid.NewGuid()}/triggers",
            new CreateAutomationTriggerRequest("Cron", "{\"cronExpression\":\"0 * * * *\"}"));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UpdateTrigger_updates_existing_trigger()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("WF UpdateTrig", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();
        var autoResponse = await client.PostAsJsonAsync("api/automations",
            new CreateAutomationRequest("UpdateTrig Auto", null, workflow!.Id, null, Array.Empty<CreateAutomationTriggerRequest>()));
        var automation = await autoResponse.Content.ReadFromJsonAsync<AutomationResponse>();

        var addResponse = await client.PostAsJsonAsync($"api/automations/{automation!.Id}/triggers",
            new CreateAutomationTriggerRequest("Cron", "{\"cronExpression\":\"0 * * * *\"}"));
        var trigger = await addResponse.Content.ReadFromJsonAsync<AutomationTriggerResponse>();

        var updateResponse = await client.PutAsJsonAsync($"api/automations/{automation.Id}/triggers/{trigger!.Id}",
            new UpdateAutomationTriggerRequest("Cron", "{\"cronExpression\":\"0 12 * * *\"}"));

        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await updateResponse.Content.ReadFromJsonAsync<AutomationTriggerResponse>();
        updated.Should().NotBeNull();
    }

    [Fact]
    public async Task UpdateTrigger_returns_404_for_nonexistent_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PutAsJsonAsync($"api/automations/{Guid.NewGuid()}/triggers/{Guid.NewGuid()}",
            new UpdateAutomationTriggerRequest("Cron", "{\"cronExpression\":\"0 * * * *\"}"));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteTrigger_returns_404_for_nonexistent_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.DeleteAsync($"api/automations/{Guid.NewGuid()}/triggers/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetExecutions_filter_by_status_Cancelled_returns_only_cancelled()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Filter WF", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();
        var autoResponse = await client.PostAsJsonAsync("api/automations",
            new CreateAutomationRequest("Filter Auto", null, workflow!.Id, null, Array.Empty<CreateAutomationTriggerRequest>()));
        var automation = await autoResponse.Content.ReadFromJsonAsync<AutomationResponse>();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
        var workflowEntity = await db.WorkflowStore().Workflows.Include(w => w.CurrentVersion).FirstAsync(w => w.Id == workflow.Id);
        var now = DateTimeOffset.UtcNow;

        var succeededLog = new ReeveWorkflow.Core.Model.WorkflowExecutionLog(
            Guid.NewGuid(), automation!.Id, workflow.Id, workflowEntity.CurrentVersion!.Id, null,
            ReeveWorkflow.Core.Model.WorkflowExecutionStatus.Running, now);
        succeededLog.Complete(ReeveWorkflow.Core.Model.WorkflowExecutionStatus.Succeeded, now.AddSeconds(1));

        var cancelledLog = new ReeveWorkflow.Core.Model.WorkflowExecutionLog(
            Guid.NewGuid(), automation.Id, workflow.Id, workflowEntity.CurrentVersion!.Id, null,
            ReeveWorkflow.Core.Model.WorkflowExecutionStatus.Running, now);
        cancelledLog.Complete(ReeveWorkflow.Core.Model.WorkflowExecutionStatus.Cancelled, now.AddSeconds(1), "Workflow execution was cancelled.");

        var timedOutLog = new ReeveWorkflow.Core.Model.WorkflowExecutionLog(
            Guid.NewGuid(), automation.Id, workflow.Id, workflowEntity.CurrentVersion!.Id, null,
            ReeveWorkflow.Core.Model.WorkflowExecutionStatus.Running, now);
        timedOutLog.Complete(ReeveWorkflow.Core.Model.WorkflowExecutionStatus.TimedOut, now.AddSeconds(1), "Workflow execution timed out after 1 seconds.");

        db.WorkflowStore().WorkflowExecutionLogs.AddRange(succeededLog, cancelledLog, timedOutLog);
        await db.SaveBothAsync();

        var cancelledResponse = await client.GetAsync($"api/automations/{automation.Id}/executions?status=Cancelled");
        cancelledResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var cancelled = await cancelledResponse.Content.ReadFromJsonAsync<PagedWorkflowExecutionsResponse>();
        cancelled.Should().NotBeNull();
        cancelled!.Items.Should().HaveCount(1);
        cancelled.Items.Single().Status.Should().Be("Cancelled");

        var timedOutResponse = await client.GetAsync($"api/automations/{automation.Id}/executions?status=TimedOut");
        timedOutResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var timedOut = await timedOutResponse.Content.ReadFromJsonAsync<PagedWorkflowExecutionsResponse>();
        timedOut.Should().NotBeNull();
        timedOut!.Items.Should().HaveCount(1);
        timedOut.Items.Single().Status.Should().Be("TimedOut");

        var allResponse = await client.GetAsync($"api/automations/{automation.Id}/executions");
        allResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var all = await allResponse.Content.ReadFromJsonAsync<PagedWorkflowExecutionsResponse>();
        all.Should().NotBeNull();
        all!.Items.Should().HaveCount(3);
    }

    [Fact]
    public async Task GetExecutions_returns_empty_list_for_existing_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("WF Exec", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();
        var autoResponse = await client.PostAsJsonAsync("api/automations",
            new CreateAutomationRequest("Exec Auto", null, workflow!.Id, null, Array.Empty<CreateAutomationTriggerRequest>()));
        var automation = await autoResponse.Content.ReadFromJsonAsync<AutomationResponse>();

        var response = await client.GetAsync($"api/automations/{automation!.Id}/executions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var executions = await response.Content.ReadFromJsonAsync<PagedWorkflowExecutionsResponse>();
        executions.Should().NotBeNull();
        executions!.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task GetExecutions_returns_404_for_nonexistent_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"api/automations/{Guid.NewGuid()}/executions");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetExecution_returns_404_for_nonexistent_automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"api/automations/{Guid.NewGuid()}/executions/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetExecution_returns_404_for_nonexistent_execution()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("WF ExecId", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();
        var autoResponse = await client.PostAsJsonAsync("api/automations",
            new CreateAutomationRequest("ExecId Auto", null, workflow!.Id, null, Array.Empty<CreateAutomationTriggerRequest>()));
        var automation = await autoResponse.Content.ReadFromJsonAsync<AutomationResponse>();

        var response = await client.GetAsync($"api/automations/{automation!.Id}/executions/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Workflow_Export_Returns200WithDto()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResp = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("ExportWF", "Desc", SeededWorkflow.StartOnly, null, null));
        var created = await createResp.Content.ReadCreatedWorkflowAsync();

        var exportResp = await client.GetAsync($"api/workflows/{created!.Id}/export");

        exportResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = await exportResp.Content.ReadFromJsonAsync<WorkflowExportDto>();
        dto!.Name.Should().Be("ExportWF");
        dto.SchemaVersion.Should().Be("1.0");
    }

    [Fact]
    public async Task Workflow_Export_Returns404_WhenNotFound()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"api/workflows/{Guid.NewGuid()}/export");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Workflow_Export_Returns401_WhenUnauthenticated()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResp = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("ExportWF401", null, SeededWorkflow.StartOnly, null, null));
        var created = await createResp.Content.ReadCreatedWorkflowAsync();

        TestAuthHandler.UserId = Guid.Empty;
        var response = await client.GetAsync($"api/workflows/{created!.Id}/export");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Workflow_ValidateImport_Returns200_ForValidDefinition()
    {
        await factory.SeedHouseholdMemberAsync();
        var dto = new WorkflowExportDto("1.0", factory.Clock.UtcNow, "Validate Me", null,
            SeededWorkflow.StartOnly, null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import/validate", dto);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<WorkflowImportValidationResult>();
        result!.MissingBlockTypeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Workflow_ValidateImport_Answers_In_This_Hosts_Vocabulary()
    {
        await factory.SeedHouseholdMemberAsync();
        var dto = new WorkflowExportDto("1.0", factory.Clock.UtcNow, "Vocabulary", null,
            SeededWorkflow.StartOnly, null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import/validate", dto);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.TryGetProperty("deviceReferenceIds", out _).Should().BeTrue();
        body.TryGetProperty("roomReferenceIds", out _).Should().BeTrue();
        body.TryGetProperty("referenceIdsByPortType", out _).Should().BeFalse(
            "the library's grouping is absorbed at this host's boundary rather than published from it");
    }

    [Fact]
    public async Task Workflow_ValidateImport_Returns400_ForInvalidJson()
    {
        await factory.SeedHouseholdMemberAsync();
        var dto = new WorkflowExportDto("1.0", factory.Clock.UtcNow, "Bad", null,
            "not-json", null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import/validate", dto);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Workflow_Import_Returns201_WithCreatedWorkflow()
    {
        await factory.SeedHouseholdMemberAsync();
        var dto = new WorkflowExportDto("1.0", factory.Clock.UtcNow, "Imported WF", "Desc",
            SeededWorkflow.StartOnly, null, null);
        var request = new WorkflowImportRequest(dto, "New Name", null, null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var workflow = await response.Content.ReadCreatedWorkflowAsync();
        workflow!.Name.Should().Be("New Name");
    }

    [Fact]
    public async Task Workflow_Import_Returns401_WhenUnauthenticated()
    {
        await factory.SeedHouseholdMemberAsync();
        var dto = new WorkflowExportDto("1.0", factory.Clock.UtcNow, "WF", null,
            SeededWorkflow.StartOnly, null, null);
        var request = new WorkflowImportRequest(dto, null, null, null, null);

        TestAuthHandler.UserId = Guid.Empty;
        var response = await client.PostAsJsonAsync("api/workflows/import", request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Executing_workflow_emits_to_hub_and_saves_node_log()
    {
        await factory.SeedHouseholdMemberAsync();

        var createRequest = new CreateWorkflowRequest("Hub Test WF", null, SeededWorkflow.WellFormed("{\"nodes\":[{\"id\":\"in1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"n1\",\"blockTypeId\":\"Math\",\"position\":{\"x\":200,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"c0\",\"sourceNodeId\":\"in1\",\"targetNodeId\":\"n1\",\"mappings\":{}}]}"), null, null);
        var wfResponse = await client.PostAsJsonAsync("api/workflows", createRequest);
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();

        var hubConnection = new Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/workflows", options =>
            {
                options.UseTestServer(factory.Server);
            })
            .Build();

        var receivedEvents = new List<string>();
        var tcsStarted = new TaskCompletionSource();
        var tcsCompleted = new TaskCompletionSource();

        hubConnection.On<System.Text.Json.JsonElement>("NodeStarted", data =>
        {
            receivedEvents.Add("node-started");
            tcsStarted.TrySetResult();
        });
        hubConnection.On<System.Text.Json.JsonElement>("NodeCompleted", data =>
        {
            receivedEvents.Add("node-completed");
            tcsCompleted.TrySetResult();
        });

        await hubConnection.StartAsync();
        try
        {
            await hubConnection.InvokeAsync("JoinWorkflow", workflow!.Id.ToString());
        }
        catch (Exception ex)
        {
            throw new Exception($"Failed to join: {ex.Message}", ex);
        }

        using var scope = factory.Services.CreateScope();
        var engine = scope.ServiceProvider.GetRequiredService<ReeveWorkflow.Abstractions.IWorkflowEngine>();
        var blockRegistry = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Automations.WorkflowBlockRegistry>();
        var blocks = string.Join(", ", blockRegistry.GetAll().Select(b => b.BlockTypeId));
        if (!blocks.Contains("Math")) throw new Exception("Math block not found. Available: " + blocks);

        using var observationScope = ReeveWorkflow.Abstractions.WorkflowRunObservationScope.Push(
            new ReeveWorkflow.Abstractions.WorkflowRunObservation { RecordLogEntries = true });
        var executeTask = engine.ExecuteAsync(workflow.Id, null, new Dictionary<string, object?>(), null, null, null, CancellationToken.None);

        await executeTask;

        await Task.WhenAny(Task.WhenAll(tcsStarted.Task, tcsCompleted.Task), Task.Delay(5000));

        receivedEvents.Should().Contain("node-started");
        receivedEvents.Should().Contain("node-completed");
        await hubConnection.StopAsync();

        var db = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
        var execLog = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(db.WorkflowStore().WorkflowExecutionLogs, e => e.WorkflowId == workflow.Id);
        var execId = execLog!.Id;

        var replayResponse = await client.GetAsync($"api/workflows/{workflow.Id}/executions/{execId}/replay");
        replayResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var replaySteps = await replayResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<WorkflowExecutionStepResponse>>();
        replaySteps.Should().NotBeEmpty();
    }
}
