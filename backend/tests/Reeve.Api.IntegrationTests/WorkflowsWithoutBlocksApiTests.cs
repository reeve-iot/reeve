using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowsWithoutBlocksApiTests
{
    private const string Refusal = "The workflow was not published: it has no blocks to run. Add a block.";
    private const string Rule = "workflow-has-no-blocks";

    private const string NoBlocks =
        """{"nodes":[{"id":"in","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""";

    private const string OneBlock =
        """{"nodes":[{"id":"in","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"m","blockTypeId":"Math","position":{"x":100,"y":0},"configuration":{"A":1,"B":2,"Op":"Add"}}],"edges":[{"id":"e","sourceNodeId":"in","targetNodeId":"m","mappings":{}}]}""";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowsWithoutBlocksApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task A_create_that_asks_to_publish_keeps_a_draft_with_the_finding()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Empty", null, NoBlocks, null, null));

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var created = (await response.Content.ReadFromJsonAsync<CreateWorkflowResponse>())!;
        created.Outcome.Should().Be(WorkflowSaveOutcome.DraftDoesNotCompile);
        created.VersionPublished.Should().BeFalse();
        created.Diagnostics.Should().ContainSingle(finding => finding.RuleId == Rule);
    }

    [Fact]
    public async Task A_save_that_asks_to_publish_keeps_a_draft_with_the_finding()
    {
        var workflowId = await CreatePublishedAsync();

        var response = await client.PutAsJsonAsync($"api/workflows/{workflowId}",
            new UpdateWorkflowRequest("Emptied", null, NoBlocks, null, null, AutoPublish: true));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain(Rule).And.Contain(nameof(WorkflowSaveOutcome.DraftDoesNotCompile));
    }

    [Fact]
    public async Task A_draft_save_without_a_block_works()
    {
        var workflowId = await CreatePublishedAsync();

        var response = await SaveDraftAsync(workflowId);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain(nameof(WorkflowSaveOutcome.DraftCompiles)).And.NotContain(Rule);
    }

    [Fact]
    public async Task Publishing_a_draft_without_a_block_answers_400_with_the_finding()
    {
        var workflowId = await CreatePublishedAsync();
        (await SaveDraftAsync(workflowId)).EnsureSuccessStatusCode();

        var response = await client.PostAsync($"api/workflows/{workflowId}/publish", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(Refusal);
    }

    [Fact]
    public async Task Rolling_back_to_a_version_without_a_block_answers_400_with_the_finding()
    {
        var workflowId = await CreatePublishedAsync();
        (await SaveDraftAsync(workflowId)).EnsureSuccessStatusCode();

        var response = await client.PostAsync($"api/workflows/{workflowId}/versions/2/rollback", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).Should().Contain(Refusal);
    }

    private Task<HttpResponseMessage> SaveDraftAsync(Guid workflowId) =>
        client.PutAsJsonAsync($"api/workflows/{workflowId}",
            new UpdateWorkflowRequest("Draft", null, NoBlocks, null, null, AutoPublish: false));

    private async Task<Guid> CreatePublishedAsync()
    {
        await factory.SeedHouseholdMemberAsync();
        var response = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Full", null, OneBlock, null, null));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadCreatedWorkflowAsync()).Id;
    }
}
