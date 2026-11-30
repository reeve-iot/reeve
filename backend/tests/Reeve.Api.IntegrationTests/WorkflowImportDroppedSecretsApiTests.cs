using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowImportDroppedSecretsApiTests
{
    private const string Input = """{"id":"__workflow_input__","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}}""";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowImportDroppedSecretsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private static string WithHeaders(string headers) =>
        $$$"""
        {"nodes":[{{{Input}}},{"id":"http1","blockTypeId":"HttpRequest","position":{"x":1,"y":1},"configuration":{"Url":"http://one.invalid/","Method":"GET","Headers":{{{headers}}}}}],
         "edges":[{"id":"e1","sourceNodeId":"__workflow_input__","targetNodeId":"http1","mappings":{}}]}
        """;

    [Fact]
    public async Task A_masked_header_in_an_imported_definition_is_answered_as_a_dropped_secret_and_the_rest_is_stored()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new WorkflowImportRequest(
            new WorkflowExportDto("1.0", DateTimeOffset.UtcNow, "Masked", null, WithHeaders("""{"Authorization":"***","X-Plain":"yes"}"""), null, null),
            null, null, null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var dropped = body.GetProperty("droppedSecrets").EnumerateArray().Single();
        dropped.GetProperty("nodeId").GetString().Should().Be("http1");
        dropped.GetProperty("input").GetString().Should().Be("Headers");
        dropped.GetProperty("key").GetString().Should().Be("Authorization");
        dropped.GetProperty("reason").GetString().Should().Be("masked");
        var stored = body.GetProperty("workflow").GetProperty("definitionJson").GetString()!;
        stored.Should().Contain("X-Plain").And.NotContain("Authorization");
    }

    [Fact]
    public async Task An_import_with_nothing_to_leave_out_answers_an_empty_list()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new WorkflowImportRequest(
            new WorkflowExportDto("1.0", DateTimeOffset.UtcNow, "Clean", null, WithHeaders("""{"X-Plain":"yes"}"""), null, null),
            null, null, null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("droppedSecrets").GetArrayLength().Should().Be(0);
    }
}
