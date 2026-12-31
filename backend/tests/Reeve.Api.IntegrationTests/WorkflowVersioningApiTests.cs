using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.EntityFrameworkCore;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowVersioningApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowVersioningApiTests(ReeveApiFactory factory)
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

    private async Task<WorkflowResponse> CreateWorkflowAsync(string name = "Test WF")
    {
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest(name, null, SeededWorkflow.OneBlock, null, null));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadCreatedWorkflowAsync())!;
    }

    [Fact]
    public async Task GetVersions_returns_200_with_versions_for_owned_workflow()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Versioned WF");

        var response = await client.GetAsync($"api/workflows/{workflow.Id}/versions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var versions = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<WorkflowVersionSummaryResponse>>();
        versions.Should().NotBeNull();
        versions!.Should().ContainSingle(v => v.VersionNumber == 1 && v.IsPublished);
    }

    [Fact]
    public async Task GetVersions_returns_404_for_another_users_workflow()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Owner WF");

        var user2Id = await factory.CreateUserAsync("user2-versions", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = user2Id;

        var response = await client.GetAsync($"api/workflows/{workflow.Id}/versions");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "a workflow owned by another user must return 404, not 403 (no existence leak)");
    }

    [Fact]
    public async Task GetVersion_returns_200_for_owned_workflow()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Owner WF Version");

        var response = await client.GetAsync($"api/workflows/{workflow.Id}/versions/1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var version = await response.Content.ReadFromJsonAsync<WorkflowVersionResponse>();
        version.Should().NotBeNull();
        version!.VersionNumber.Should().Be(1);
    }

    [Fact]
    public async Task GetVersion_returns_404_for_another_users_workflow()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Private WF");

        var user2Id = await factory.CreateUserAsync("user2-getversion", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = user2Id;

        var response = await client.GetAsync($"api/workflows/{workflow.Id}/versions/1");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "a workflow version owned by another user must return 404, not 403");
    }

    [Fact]
    public async Task DiffVersions_returns_404_for_another_users_workflow()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Diff WF");

        var updateRequest = new UpdateWorkflowRequest("Diff WF", null, "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"n1\",\"targetNodeId\":\"math\",\"mappings\":{}}]}", null, null);
        await client.PutAsJsonAsync($"api/workflows/{workflow.Id}", updateRequest);

        var user2Id = await factory.CreateUserAsync("user2-diff", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = user2Id;

        var response = await client.GetAsync($"api/workflows/{workflow.Id}/versions/1/diff/2");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "diff on another user's workflow must return 404, not 403");
    }

    [Fact]
    public async Task DiffVersions_returns_200_for_owned_workflow()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Diff My WF");

        var updateRequest = new UpdateWorkflowRequest("Diff My WF", null, "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"n1\",\"targetNodeId\":\"math\",\"mappings\":{}}]}", null, null);
        await client.PutAsJsonAsync($"api/workflows/{workflow.Id}", updateRequest);

        var response = await client.GetAsync($"api/workflows/{workflow.Id}/versions/1/diff/2");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var diff = await response.Content.ReadFromJsonAsync<WorkflowDiffResponse>();
        diff.Should().NotBeNull();
    }

    [Fact]
    public async Task Rollback_returns_403_for_another_users_workflow()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Cross User Rollback WF");

        var user2Id = await factory.CreateUserAsync("user2-rollback-404", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = user2Id;

        var response = await client.PostAsync($"api/workflows/{workflow.Id}/versions/1/rollback", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Rollback_returns_403_without_rollback_permission()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Rollback WF");

        var updateRequest = new UpdateWorkflowRequest("Rollback WF", null, "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"n1\",\"targetNodeId\":\"math\",\"mappings\":{}}]}", null, null);
        await client.PutAsJsonAsync($"api/workflows/{workflow.Id}", updateRequest);

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkflowsVersionsRollback);

        var response = await client.PostAsync($"api/workflows/{workflow.Id}/versions/1/rollback", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Rollback_returns_200_and_creates_new_version()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Rollback OK WF");

        var updateRequest = new UpdateWorkflowRequest("Rollback OK WF", null, "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"n1\",\"targetNodeId\":\"math\",\"mappings\":{}}]}", null, null);
        await client.PutAsJsonAsync($"api/workflows/{workflow.Id}", updateRequest);

        var response = await client.PostAsync($"api/workflows/{workflow.Id}/versions/1/rollback", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<WorkflowResponse>();
        result.Should().NotBeNull();
        result!.DraftVersionId.Should().BeNull();

        var versionsResponse = await client.GetAsync($"api/workflows/{workflow.Id}/versions");
        var versions = await versionsResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<WorkflowVersionSummaryResponse>>();
        versions!.Should().HaveCount(3);
    }

    [Fact]
    public async Task PublishDraft_returns_200_for_workflow_with_draft()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Publish WF");

        var updateRequest = new UpdateWorkflowRequest("Publish WF", null, "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"n1\",\"targetNodeId\":\"math\",\"mappings\":{}}]}", null, null, AutoPublish: false);
        await client.PutAsJsonAsync($"api/workflows/{workflow.Id}", updateRequest);

        var response = await client.PostAsync($"api/workflows/{workflow.Id}/publish", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<WorkflowResponse>();
        result.Should().NotBeNull();
        result!.DraftVersionId.Should().BeNull();
        result.CurrentVersionId.Should().NotBeNull();
    }

    [Fact]
    public async Task PublishDraft_returns_400_when_no_draft_exists()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("No Draft WF");

        var response = await client.PostAsync($"api/workflows/{workflow.Id}/publish", null);

        await ProblemAsync(response, HttpStatusCode.BadRequest,
            $"Workflow '{workflow.Id}' does not have a draft version to publish.");
    }

    [Fact]
    public async Task Rollback_to_the_active_version_answers_400_naming_it()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Rollback to active");

        var response = await client.PostAsync($"api/workflows/{workflow.Id}/versions/1/rollback", null);

        await ProblemAsync(response, HttpStatusCode.BadRequest,
            "Cannot rollback to version 1 because it is already the active version.");
    }

    [Fact]
    public async Task Rollback_to_a_version_the_workflow_does_not_have_answers_404()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Rollback to missing");

        var response = await client.PostAsync($"api/workflows/{workflow.Id}/versions/99/rollback", null);

        await ProblemAsync(response, HttpStatusCode.NotFound, "Workflow version not found");
    }

    private static async Task<JsonElement> ProblemAsync(
        HttpResponseMessage response, HttpStatusCode status, string detail)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(status, body);
        var root = JsonElement.Parse(body);
        root.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["status", "detail", "instance", "traceId"], body);
        root.GetProperty("status").GetInt32().Should().Be((int)status);
        root.GetProperty("detail").GetString().Should().Be(detail);
        root.GetProperty("instance").GetString().Should().Be(response.RequestMessage!.RequestUri!.AbsolutePath);
        root.GetProperty("traceId").GetString().Should().NotBeNullOrEmpty();
        return root;
    }

    [Fact]
    public async Task PublishDraft_returns_404_for_another_users_workflow()
    {
        await factory.SeedHouseholdMemberAsync();

        var updateRequest = new UpdateWorkflowRequest("Publish Foreign WF", null, "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"n1\",\"targetNodeId\":\"math\",\"mappings\":{}}]}", null, null, AutoPublish: false);

        var workflow = await CreateWorkflowAsync("Publish Foreign WF");
        await client.PutAsJsonAsync($"api/workflows/{workflow.Id}", updateRequest);

        var user2Id = await factory.CreateUserAsync("user2-publish", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = user2Id;

        var response = await client.PostAsync($"api/workflows/{workflow.Id}/publish", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private const string DoesNotCompile = "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"NoSuchBlock\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}}],\"edges\":[]}";
    private const string KnownBlocksDoNotCompile = "{\"nodes\":[{\"id\":\"in1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},"
        + "{\"id\":\"n1\",\"blockTypeId\":\"Math\",\"position\":{\"x\":200,\"y\":0},\"configuration\":{\"A\":\"expr:${parameter.missing}\",\"B\":2,\"Op\":\"Add\"}}],"
        + "\"edges\":[{\"id\":\"c0\",\"sourceNodeId\":\"in1\",\"targetNodeId\":\"n1\",\"mappings\":{}}]}";
    private const string Compiles = "{\"nodes\":[{\"id\":\"n1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"n1\",\"targetNodeId\":\"math\",\"mappings\":{}}]}";

    private async Task<WorkflowResponse> GetWorkflowAsync(Guid workflowId)
    {
        var response = await client.GetAsync($"api/workflows/{workflowId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<WorkflowResponse>())!;
    }

    [Fact]
    public async Task Create_of_a_definition_that_does_not_compile_answers_201_with_the_draft_and_its_diagnostics()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("Draft only", null, SeededWorkflow.WellFormed(DoesNotCompile), null, null));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = (await response.Content.ReadFromJsonAsync<CreateWorkflowResponse>())!;
        created.VersionPublished.Should().BeFalse();
        created.PublishDeferred.Should().BeFalse();
        created.Workflow.CurrentVersionId.Should().BeNull();
        created.Workflow.DraftVersionId.Should().NotBeNull();
        created.Workflow.DefinitionJson.Should().Contain("NoSuchBlock", "the response shows the documents the author sent");
        created.Diagnostics.Should().ContainSingle(d => d.RuleId == "block-type-unknown").Which.NodeId.Should().Be("n1");
    }

    [Fact]
    public async Task Import_answers_the_same_envelope_as_create()
    {
        await factory.SeedHouseholdMemberAsync();
        var definition = new WorkflowExportDto("1.0", DateTimeOffset.UtcNow, "Imported", null, Compiles, null, null, null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import", new WorkflowImportRequest(definition, null, null, null, null));

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var imported = (await response.Content.ReadFromJsonAsync<CreateWorkflowResponse>())!;
        imported.VersionPublished.Should().BeTrue();
        imported.Workflow.CurrentVersionId.Should().NotBeNull();
        imported.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Import_that_does_not_compile_answers_400_with_the_diagnostics_and_stores_nothing()
    {
        await factory.SeedHouseholdMemberAsync();
        var definition = new WorkflowExportDto("1.0", DateTimeOffset.UtcNow, "Imported draft", null, KnownBlocksDoNotCompile, null, null, null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import", new WorkflowImportRequest(definition, null, null, null, null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("diagnostics").EnumerateArray()
            .Should().Contain(d => d.GetProperty("ruleId").GetString() == "expression-out-of-scope" && d.GetProperty("nodeId").GetString() == "n1");
        (await client.GetStringAsync("api/workflows")).Should().NotContain("Imported draft");
    }

    [Fact]
    public async Task Update_that_publishes_answers_the_envelope_with_no_diagnostics()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Publishes");

        var response = await client.PutAsJsonAsync($"api/workflows/{workflow.Id}",
            new UpdateWorkflowRequest("Publishes", null, Compiles, null, null, AutoPublish: true));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = (await response.Content.ReadFromJsonAsync<UpdateWorkflowResponse>())!;
        updated.VersionPublished.Should().BeTrue();
        updated.Diagnostics.Should().BeEmpty();
        updated.Workflow.CurrentVersionNumber.Should().Be(2);
    }

    [Fact]
    public async Task PublishDraft_of_a_draft_that_does_not_compile_answers_400_with_the_diagnostics_and_changes_nothing()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Refused publish");
        (await client.PutAsJsonAsync($"api/workflows/{workflow.Id}",
            new UpdateWorkflowRequest("Refused publish", null, DoesNotCompile, null, null, AutoPublish: false)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PostAsync($"api/workflows/{workflow.Id}/publish", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.EnumerateObject().Select(p => p.Name).Should()
            .BeEquivalentTo("title", "status", "detail", "instance", "traceId", "diagnostics");
        body.RootElement.GetProperty("detail").GetString().Should()
            .StartWith("The workflow does not compile: ").And.Contain(" problem(s), the first is block-type-unknown: ");
        body.RootElement.GetProperty("diagnostics").EnumerateArray()
            .Should().Contain(d => d.GetProperty("ruleId").GetString() == "block-type-unknown");
        (await GetWorkflowAsync(workflow.Id)).CurrentVersionId.Should().Be(workflow.CurrentVersionId);
    }

    [Fact]
    public async Task Update_repeating_an_unreadable_draft_with_AutoPublish_answers_400_naming_the_rule_and_stores_nothing()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Stored draft");
        var drafted = await client.PutAsJsonAsync($"api/workflows/{workflow.Id}",
            new UpdateWorkflowRequest("Stored draft", null, Compiles, null, null, AutoPublish: false));
        var draftId = (await drafted.Content.ReadFromJsonAsync<UpdateWorkflowResponse>())!.Workflow.DraftVersionId!.Value;
        const string unreadable = "{\"nodes\":[],\"connections\":[]}";
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowVersions
                .Where(v => v.Id == draftId)
                .ExecuteUpdateAsync(set => set.SetProperty(v => v.DefinitionJson, unreadable));
        }

        var stored = (await client.GetFromJsonAsync<WorkflowVersionResponse>($"api/workflows/{workflow.Id}/versions/2"))!;
        System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(stored.DefinitionJson), System.Text.Json.Nodes.JsonNode.Parse(unreadable)).Should().BeTrue();

        var response = await client.PutAsJsonAsync($"api/workflows/{workflow.Id}",
            new UpdateWorkflowRequest("Renamed", null, stored.DefinitionJson, stored.InputParametersJson, stored.OutputParametersJson, AutoPublish: true));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
            body.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("title", "status", "detail", "instance", "traceId");
        var problem = (await response.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>())!;
        problem.Detail.Should().StartWith("The workflow is invalid:");
        var after = await GetWorkflowAsync(workflow.Id);
        after.Name.Should().Be("Stored draft");
        after.DraftVersionId.Should().Be(draftId);
        after.CurrentVersionId.Should().Be(workflow.CurrentVersionId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Two_overlapping_default_saves_on_two_replicas_answer_409_to_the_overtaken_one(int overtaken)
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = await CreateWorkflowAsync("Overlapping saves");
        CompileGate[] gates = [new(), new()];
        await using var replicaA = factory.ReplicaWith(gates[0]);
        await using var replicaB = factory.ReplicaWith(gates[1]);
        WebApplicationFactory<Program>[] replicas = [replicaA, replicaB];
        using var heldClient = replicas[overtaken].CreateClient();
        using var overtakingClient = replicas[1 - overtaken].CreateClient();
        const string held = "{\"nodes\":[{\"id\":\"held\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"held\",\"targetNodeId\":\"math\",\"mappings\":{}}]}";
        const string overtaking = "{\"nodes\":[{\"id\":\"overtaking\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],\"edges\":[{\"id\":\"e0\",\"sourceNodeId\":\"overtaking\",\"targetNodeId\":\"math\",\"mappings\":{}}]}";

        gates[overtaken].Arm();
        var heldSave = heldClient.PutAsJsonAsync($"api/workflows/{workflow.Id}",
            new UpdateWorkflowRequest("Overlapping saves", null, held, null, null, AutoPublish: true));
        (await gates[overtaken].Reached.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeTrue();
        var overtakingResponse = await overtakingClient.PutAsJsonAsync($"api/workflows/{workflow.Id}",
            new UpdateWorkflowRequest("Overlapping saves", null, overtaking, null, null, AutoPublish: true));
        gates[overtaken].Release();
        var heldResponse = await heldSave;

        overtakingResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await overtakingResponse.Content.ReadFromJsonAsync<UpdateWorkflowResponse>())!.VersionPublished.Should().BeTrue();
        heldResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = (await heldResponse.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>())!;
        problem.Detail.Should().Contain("nothing was published");
        var after = await GetWorkflowAsync(workflow.Id);
        after.DefinitionJson.Should().Contain("overtaking").And.NotContain("\"held\"");
        after.DraftVersionId.Should().BeNull();
    }
}
