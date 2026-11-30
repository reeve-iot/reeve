using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using CreateWorkflowRequest = Reeve.Contracts.CreateWorkflowRequest;
using UpdateWorkflowRequest = Reeve.Contracts.UpdateWorkflowRequest;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Editor;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowPropertyLiteralApiTests : IDisposable
{
    private const string Rule = "literal-port-value-invalid";
    private const string Device = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowPropertyLiteralApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => factory.Clock.Reset();

    public static TheoryData<string> MalformedLiterals() => new()
    {
        "\"light.isOn\"",
        "{\"key\":\"light.isOn\"}",
        "{\"deviceId\":\"" + Device + "\"}",
        "{\"deviceId\":\"" + Device + "\",\"key\":\"light.isOn\",\"channel\":1}",
        "{\"deviceId\":\"not-a-uuid\",\"key\":\"light.isOn\"}",
    };

    private static string Definition(string targetLiteral) =>
        "{\"nodes\":[{\"id\":\"start\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},"
        + "{\"id\":\"set\",\"blockTypeId\":\"SetProperty\",\"position\":{\"x\":200,\"y\":0},\"configuration\":{},\"typeArguments\":{\"T\":\"Boolean\"}}],"
        + "\"edges\":[{\"id\":\"e1\",\"sourceNodeId\":\"start\",\"targetNodeId\":\"set\",\"mappings\":"
        + "{\"Target\":{\"type\":\"literal\",\"literalValue\":" + targetLiteral + "},\"Value\":{\"type\":\"literal\",\"literalValue\":true}}}]}";

    private static void ShouldBeTheLiteralRefusal(IEnumerable<string> rules) =>
        rules.Should().Equal([Rule], "the one malformed literal is the only finding and no compilation-fault is thrown out of the compile");

    [Theory]
    [MemberData(nameof(MalformedLiterals))]
    public async Task A_save_a_draft_analysis_and_a_publish_each_answer_literal_port_value_invalid(string literal)
    {
        await factory.SeedHouseholdMemberAsync();
        var definition = Definition(literal);

        using var created = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("Malformed literal", null, SeededWorkflow.StartOnly, null, null));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var workflowId = (await created.Content.ReadCreatedWorkflowAsync()).Id;

        using var analysis = await client.PostAsJsonAsync("api/workflows/analysis", new DraftAnalysisRequest(null, 1, definition));
        analysis.StatusCode.Should().Be(HttpStatusCode.OK, await analysis.Content.ReadAsStringAsync());
        ShouldBeTheLiteralRefusal((await analysis.Content.ReadFromJsonAsync<DraftAnalysisResponse>())!.Diagnostics.Select(d => d.RuleId));

        using var saved = await client.PutAsJsonAsync($"api/workflows/{workflowId}",
            new UpdateWorkflowRequest("Malformed literal", null, definition, null, null, AutoPublish: false));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var save = (await saved.Content.ReadFromJsonAsync<UpdateWorkflowResponse>())!;
        save.Outcome.Should().Be(WorkflowSaveOutcome.DraftDoesNotCompile);
        ShouldBeTheLiteralRefusal(save.Diagnostics.Select(d => d.RuleId));

        using var published = await client.PostAsync($"api/workflows/{workflowId}/publish", null);
        published.StatusCode.Should().Be(HttpStatusCode.BadRequest, await published.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await published.Content.ReadAsStringAsync());
        ShouldBeTheLiteralRefusal(body.RootElement.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("ruleId").GetString()!));
    }
}
