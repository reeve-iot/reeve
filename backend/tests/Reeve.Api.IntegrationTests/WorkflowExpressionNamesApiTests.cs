using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowExpressionNamesApiTests(ReeveApiFactory factory) : IAsyncLifetime
{
    private const string Named = "KitchenLight.brightness";

    private static readonly string Outputs = JsonSerializer.Serialize(new[] { new { name = "brightness", type = "Number" } });

    private readonly HttpClient client = factory.CreateClient();
    private Guid deviceId;

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        deviceId = await factory.CreateLogicalDeviceAsync("Light", "KitchenLight", null, pluginId, "ext-1");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task A_saved_workflow_holds_ids_runs_and_is_unchanged_by_the_same_names_again()
    {
        var helperId = await CreateHelperAsync("brightness", deviceId);

        var created = await CreateAsync(Definition(Named));
        var workflowId = created.GetProperty("workflow").GetProperty("id").GetGuid();
        var run = await client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        var again = await client.PutAsJsonAsync($"api/workflows/{workflowId}",
            new UpdateWorkflowRequest("Brightness", null, Definition(Named), null, Outputs));

        created.GetProperty("outcome").GetString().Should().Be("Published");
        StoredDefinition(created).Should().Contain($"helper.{helperId:N}").And.NotContain(Named);
        run.EnsureSuccessStatusCode();
        (await run.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("brightness").GetDouble().Should().Be(75);
        (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString().Should().Be("Unchanged");
    }

    [Fact]
    public async Task A_standalone_helper_typed_by_name_is_stored_by_id()
    {
        var helperId = await CreateHelperAsync("vacation", null);

        var created = await CreateAsync(Definition("vacation"));

        StoredDefinition(created).Should().Contain($"helper.{helperId:N}");
    }

    [Fact]
    public async Task Publishing_a_draft_that_was_kept_with_names_stores_ids()
    {
        var draft = await CreateAsync(Definition(Named));
        var workflowId = draft.GetProperty("workflow").GetProperty("id").GetGuid();
        var helperId = await CreateHelperAsync("brightness", deviceId);

        var published = await client.PostAsync($"api/workflows/{workflowId}/publish", null);

        draft.GetProperty("outcome").GetString().Should().Be("DraftDoesNotCompile");
        draft.GetProperty("diagnostics")[0].GetProperty("portName").GetString().Should().Be("Expression");
        draft.GetProperty("diagnostics")[0].GetProperty("message").GetString().Should().Contain("at position");
        StoredDefinition(draft).Should().Contain(Named);
        published.EnsureSuccessStatusCode();
        (await published.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("definitionJson").GetString()
            .Should().Contain($"helper.{helperId:N}");
    }

    [Fact]
    public async Task A_helper_of_a_device_the_author_cannot_see_is_not_found_by_name()
    {
        await CreateHelperAsync("brightness", deviceId);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.DeviceAccessOverrides.Add(
                new DeviceAccessOverride(TestAuthHandler.UserId, deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        var created = await CreateAsync(Definition(Named));

        created.GetProperty("outcome").GetString().Should().Be("DraftDoesNotCompile");
        StoredDefinition(created).Should().Contain(Named);
    }

    [Fact]
    public async Task An_imported_workflow_holds_ids()
    {
        var helperId = await CreateHelperAsync("brightness", deviceId);

        var imported = await client.PostAsJsonAsync("api/workflows/import", new WorkflowImportRequest(
            new WorkflowExportDto("1.0", DateTimeOffset.UnixEpoch, "Imported", null, Definition(Named), null, Outputs, null, null),
            null, null, null, null));

        imported.EnsureSuccessStatusCode();
        StoredDefinition(await imported.Content.ReadFromJsonAsync<JsonElement>()).Should().Contain($"helper.{helperId:N}");
    }

    [Fact]
    public async Task The_workflow_editor_is_offered_every_helper_by_id()
    {
        var attached = await CreateHelperAsync("brightness", deviceId);
        var standalone = await CreateHelperAsync("vacation", null);

        var schema = await client.GetFromJsonAsync<JsonElement>("api/expressions/context-schema?scope=global");

        schema.GetProperty("namespaces").EnumerateArray().Single(root => root.GetProperty("name").GetString() == "helper")
            .GetProperty("children").EnumerateArray().Select(helper => helper.GetProperty("reference").GetString())
            .Should().BeEquivalentTo($"{attached:N}", $"{standalone:N}");
    }

    private async Task<Guid> CreateHelperAsync(string name, Guid? device)
    {
        var response = await client.PostAsJsonAsync("api/helpers", new CreateHelperRequest("Number", name, name, "75", "{}", device));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> CreateAsync(string definition)
    {
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("Brightness", null, definition, null, Outputs));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string StoredDefinition(JsonElement saved) =>
        saved.GetProperty("workflow").GetProperty("definitionJson").GetString()!;

    private static string Definition(string helper) => SeededWorkflow.WellFormed(JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
            new { id = "read1", blockTypeId = "Expression", configuration = new { Expression = "expr:${helper." + helper + "}" } },
            new { id = "out1", blockTypeId = "WorkflowOutput", configuration = new { } },
        },
        edges = new object[]
        {
            new { id = "c1", sourceNodeId = "in1", targetNodeId = "read1", mappings = new { } },
            new
            {
                id = "c2", sourceNodeId = "read1", targetNodeId = "out1",
                mappings = new { brightness = new { type = "direct", sourceOutputName = "Result" } },
            },
        },
    }));
}
