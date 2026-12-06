using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowFolderMetadataApiTests
{
    private const string Definition = "{\"nodes\":[{\"id\":\"in\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}}],\"edges\":[]}";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowFolderMetadataApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Theory]
    [InlineData("create", "colour", "red", WorkflowFolderRefusalCodes.KeyRefused)]
    [InlineData("update", "colour", "red", WorkflowFolderRefusalCodes.KeyRefused)]
    [InlineData("create", "FolderId", "5f0f1c52-77c8-4a62-a1f2-6f3f9bb0a001", WorkflowFolderRefusalCodes.KeyRefused)]
    [InlineData("update", "FolderId", "5f0f1c52-77c8-4a62-a1f2-6f3f9bb0a001", WorkflowFolderRefusalCodes.KeyRefused)]
    [InlineData("create", "folderId", "not-a-folder", WorkflowFolderRefusalCodes.FolderMalformed)]
    [InlineData("update", "folderId", "not-a-folder", WorkflowFolderRefusalCodes.FolderMalformed)]
    [InlineData("create", "folderId", "", WorkflowFolderRefusalCodes.FolderMalformed)]
    [InlineData("update", "folderId", "", WorkflowFolderRefusalCodes.FolderMalformed)]
    public async Task A_save_naming_another_key_or_a_value_that_is_no_folder_id_is_a_400_with_a_code_and_changes_nothing(
        string door, string key, string value, string code)
    {
        await factory.SeedHouseholdMemberAsync();
        var folder = await CreateFolderAsync("Kept");
        var workflowId = await CreateWorkflowAsync("Kept", folder);
        var before = await GetAsync(workflowId);
        var metadata = new Dictionary<string, string> { [key] = value };

        using var answer = door == "create"
            ? await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Second", null, Definition, null, null, metadata))
            : await client.PutAsJsonAsync($"api/workflows/{workflowId}", new UpdateWorkflowRequest("Renamed", null, Definition, null, null, metadata));

        await ShouldBeRefusedAsync(answer, code);
        (await GetAsync(workflowId)).Should().BeEquivalentTo(before, "a refused save writes nothing");
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().Workflows.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("create", "missing")]
    [InlineData("update", "missing")]
    [InlineData("create", "another user's")]
    [InlineData("update", "another user's")]
    public async Task A_save_into_a_folder_the_caller_does_not_own_is_a_400_with_a_code_and_changes_nothing(string door, string kind)
    {
        await factory.SeedHouseholdMemberAsync();
        var own = await CreateFolderAsync("Own");
        var workflowId = await CreateWorkflowAsync("Kept", own);
        var before = await GetAsync(workflowId);
        var foreign = kind == "missing" ? Guid.NewGuid() : await CreateForeignFolderAsync();
        var metadata = new Dictionary<string, string> { ["folderId"] = foreign.ToString("D") };

        using var answer = door == "create"
            ? await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Second", null, Definition, null, null, metadata))
            : await client.PutAsJsonAsync($"api/workflows/{workflowId}", new UpdateWorkflowRequest("Renamed", null, Definition, null, null, metadata));

        await ShouldBeRefusedAsync(answer, WorkflowFolderRefusalCodes.FolderNotFound);
        (await GetAsync(workflowId)).Should().BeEquivalentTo(before);
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().Workflows.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_workflow_is_moved_between_folders_and_out_of_every_folder_by_its_host_metadata()
    {
        await factory.SeedHouseholdMemberAsync();
        var first = await CreateFolderAsync("First");
        var second = await CreateFolderAsync("Second");
        var workflowId = await CreateWorkflowAsync("Moves", first);
        (await GetAsync(workflowId)).HostMetadata.Should().Equal(Placed(first));

        await UpdateAsync(workflowId, Placed(second));
        (await GetAsync(workflowId)).HostMetadata.Should().Equal(Placed(second));
        (await ListedFolderAsync(workflowId)).Should().Be(second.ToString("D"), "the summary shows the same folder as the workflow");

        await UpdateAsync(workflowId, null);
        (await GetAsync(workflowId)).HostMetadata.Should().BeNull("null clears the folder");
        (await ListedFolderAsync(workflowId)).Should().BeNull();

        await UpdateAsync(workflowId, Placed(first));
        await UpdateAsync(workflowId, new Dictionary<string, string>());
        (await GetAsync(workflowId)).HostMetadata.Should().BeNull("an empty map reads as null, as it is stored");
    }

    [Fact]
    public async Task A_save_that_names_no_host_metadata_clears_the_folder_it_does_not_keep_it()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync("Kept", await CreateFolderAsync("Folder"));

        using var answer = await client.PutAsJsonAsync($"api/workflows/{workflowId}", new { name = "Renamed", definitionJson = Definition });

        answer.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetAsync(workflowId)).HostMetadata.Should().BeNull("an update replaces the whole map, and an absent one is null");
    }

    [Fact]
    public async Task A_folder_deleted_over_the_api_leaves_its_workflows_at_the_root()
    {
        await factory.SeedHouseholdMemberAsync();
        var folder = await CreateFolderAsync("Doomed");
        var workflowId = await CreateWorkflowAsync("Member", folder);

        using var deleted = await client.DeleteAsync($"api/automation-folders/{folder}");

        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GetAsync(workflowId)).HostMetadata.Should().BeNull();
    }

    private static async Task ShouldBeRefusedAsync(HttpResponseMessage answer, string code)
    {
        var text = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        using var body = JsonDocument.Parse(text);
        body.RootElement.GetProperty(WorkflowStartRefusedException.ProblemExtension).GetString().Should().Be(code);
        body.RootElement.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
    }

    private static Dictionary<string, string> Placed(Guid folder) => new() { ["folderId"] = folder.ToString("D") };

    private async Task<Guid> CreateFolderAsync(string name)
    {
        using var answer = await client.PostAsJsonAsync("api/automation-folders", new CreateAutomationFolderRequest(name, null, null));
        return (await answer.Content.ReadFromJsonAsync<AutomationFolderResponse>())!.Id;
    }

    private async Task<Guid> CreateForeignFolderAsync()
    {
        var other = await factory.CreateUserAsync($"other-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var folder = new AutomationFolder(Guid.NewGuid(), "Theirs", null, null, other, factory.Clock.UtcNow);
        db.AutomationFolders.Add(folder);
        await db.SaveChangesAsync();
        return folder.Id;
    }

    private async Task<Guid> CreateWorkflowAsync(string name, Guid folder)
    {
        using var answer = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest(name, null, Definition, null, null, Placed(folder)));
        answer.StatusCode.Should().Be(HttpStatusCode.Created, await answer.Content.ReadAsStringAsync());
        return (await answer.Content.ReadFromJsonAsync<CreateWorkflowResponse>())!.Workflow.Id;
    }

    private async Task UpdateAsync(Guid workflowId, Dictionary<string, string>? metadata)
    {
        using var answer = await client.PutAsJsonAsync($"api/workflows/{workflowId}", new UpdateWorkflowRequest("Moves", null, Definition, null, null, metadata));
        answer.StatusCode.Should().Be(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
    }

    private async Task<WorkflowResponse> GetAsync(Guid workflowId) =>
        (await client.GetFromJsonAsync<WorkflowResponse>($"api/workflows/{workflowId}"))!;

    private async Task<string?> ListedFolderAsync(Guid workflowId)
    {
        var listed = await client.GetFromJsonAsync<List<WorkflowSummaryResponse>>("api/workflows");
        return listed!.Single(workflow => workflow.Id == workflowId).HostMetadata?.GetValueOrDefault("folderId");
    }
}
