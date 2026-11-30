using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowDefinitionRefusalApiTests
{
    private const string Node = "\"id\":\"a\",\"blockTypeId\":\"WorkflowInput\"";

    public static TheoryData<string, string, string> Unreadable => new()
    {
        { "{\"nodes\":[{" + Node + ",\"configuration\":{}}],\"edges\":[]}", "/nodes/0/position", "a node with no 'position'" },
        { "{\"nodes\":[{" + Node + ",\"position\":{\"x\":0,\"y\":0}}],\"edges\":[]}", "/nodes/0/configuration", "a node with no 'configuration'" },
        { "{\"nodes\":[{" + Node + ",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}}]}", "/edges", "with no 'edges'" },
        {
            "{\"nodes\":[{" + Node + ",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},"
            + "{\"id\":\"b\",\"blockTypeId\":\"WorkflowOutput\",\"position\":{\"x\":1,\"y\":0},\"configuration\":{}}],"
            + "\"edges\":[{\"id\":\"e\",\"sourceNodeId\":\"a\",\"targetNodeId\":\"b\",\"mappings\":[]}]}",
            "/edges/0/mappings", "an array where an object is required"
        },
    };

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowDefinitionRefusalApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private static async Task ShouldRefuseAsync(HttpResponseMessage response, string pointer, string detail)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("rule L7").And.Contain(pointer).And.Contain(detail);
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task Create_refuses_an_unreadable_definition_and_stores_nothing(string definition, string pointer, string detail)
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Refused create", null, definition, null, null));

        await ShouldRefuseAsync(response, pointer, detail);
        var listed = await client.GetStringAsync("api/workflows");
        listed.Should().NotContain("Refused create");
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task Update_refuses_an_unreadable_definition_and_keeps_the_workflow_as_it_was(string definition, string pointer, string detail)
    {
        await factory.SeedHouseholdMemberAsync();
        var created = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Kept", null, SeededWorkflow.StartOnly, null, null));
        var workflow = (await created.Content.ReadCreatedWorkflowAsync())!;

        var response = await client.PutAsJsonAsync($"api/workflows/{workflow.Id}",
            new UpdateWorkflowRequest("Renamed", null, definition, null, null, AutoPublish: false));

        await ShouldRefuseAsync(response, pointer, detail);
        var after = (await client.GetFromJsonAsync<WorkflowResponse>($"api/workflows/{workflow.Id}"))!;
        after.Name.Should().Be("Kept");
        after.DraftVersionId.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task Import_refuses_an_unreadable_definition(string definition, string pointer, string detail)
    {
        await factory.SeedHouseholdMemberAsync();
        var dto = new WorkflowExportDto("1.0", factory.Clock.UtcNow, "Refused import", null, definition, null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import", new WorkflowImportRequest(dto, null, null, null, null));

        await ShouldRefuseAsync(response, pointer, detail);
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task Import_validation_refuses_an_unreadable_definition(string definition, string pointer, string detail)
    {
        await factory.SeedHouseholdMemberAsync();
        var dto = new WorkflowExportDto("1.0", factory.Clock.UtcNow, "Refused validation", null, definition, null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import/validate", dto);

        await ShouldRefuseAsync(response, pointer, detail);
    }
}
