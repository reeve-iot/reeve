using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.EntityFrameworkCore;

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
        var second = await again.Content.ReadFromJsonAsync<JsonElement>();
        second.GetProperty("outcome").GetString().Should().Be("Unchanged");
        (await client.GetFromJsonAsync<JsonElement>($"api/workflows/{workflowId}/versions")).GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task A_name_inside_a_nested_canvas_is_stored_as_an_id()
    {
        var helperId = await CreateHelperAsync("brightness", deviceId);
        var nested = Nested(Named);

        var response = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Nested", null, nested, null, null));

        response.EnsureSuccessStatusCode();
        StoredDefinition(await response.Content.ReadFromJsonAsync<JsonElement>())
            .Should().Contain($"helper.{helperId:N}").And.NotContain(Named);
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

        var hidden = await CreateAsync(Definition(Named));
        var unknown = await CreateAsync(Definition("NoSuchDevice.brightness"), "Unknown");

        hidden.GetProperty("outcome").GetString().Should().Be("DraftDoesNotCompile");
        StoredDefinition(hidden).Should().Contain(Named);
        Messages(hidden).Should().Equal(Messages(unknown).Select(message => message.Replace("NoSuchDevice", "KitchenLight", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Rolling_back_to_a_version_with_names_says_to_write_the_reference_again()
    {
        await CreateHelperAsync("brightness", deviceId);
        var workflowId = (await CreateAsync(Definition(Named))).GetProperty("workflow").GetProperty("id").GetGuid();
        await CreateHelperAsync("other", deviceId);
        (await client.PutAsJsonAsync($"api/workflows/{workflowId}",
            new UpdateWorkflowRequest("Brightness", null, Definition("KitchenLight.other"), null, Outputs))).EnsureSuccessStatusCode();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            await db.WorkflowVersions.Where(version => version.WorkflowId == workflowId && version.VersionNumber == 1)
                .ExecuteUpdateAsync(set => set.SetProperty(version => version.DefinitionJson, Definition(Named)));
        }

        var rolledBack = await client.PostAsync($"api/workflows/{workflowId}/versions/1/rollback", null);

        rolledBack.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await rolledBack.Content.ReadAsStringAsync()).Should().Contain("Write the reference again in the editor and publish.");
    }

    [Fact]
    public async Task An_imported_workflow_holds_ids()
    {
        var helperId = await CreateHelperAsync("brightness", deviceId);

        var export = new WorkflowExportDto("1.0", DateTimeOffset.UnixEpoch, "Imported", null, Definition(Named), null, Outputs, null, null);

        var preview = await client.PostAsJsonAsync("api/workflows/import/validate", export);
        var imported = await client.PostAsJsonAsync("api/workflows/import",
            new WorkflowImportRequest(export, null, null, null, null));

        preview.IsSuccessStatusCode.Should().BeTrue(await preview.Content.ReadAsStringAsync());
        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());
        StoredDefinition(await imported.Content.ReadFromJsonAsync<JsonElement>()).Should().Contain($"helper.{helperId:N}");
    }

    [Fact]
    public async Task An_export_names_a_standalone_helper_and_the_import_finds_the_one_of_that_name()
    {
        var original = await CreateHelperAsync("vacation", null);
        var workflowId = (await CreateAsync(Definition("vacation"))).GetProperty("workflow").GetProperty("id").GetGuid();
        var export = await client.GetFromJsonAsync<JsonElement>($"api/workflows/{workflowId}/export");
        var replacement = await ReplaceHelperAsync(original, "vacation");

        var imported = await client.PostAsJsonAsync("api/workflows/import",
            new { definition = export, overrideName = "Imported" });

        export.GetProperty("definitionJson").GetString().Should().Contain("helper.vacation").And.NotContain($"{original:N}");
        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());
        StoredDefinition(await imported.Content.ReadFromJsonAsync<JsonElement>()).Should().Contain($"helper.{replacement:N}");
    }

    [Fact]
    public async Task A_bundle_names_a_standalone_helper_of_a_nested_canvas_and_the_import_finds_it_again()
    {
        var original = await CreateHelperAsync("vacation", null);
        var created = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("Nested", null, Nested("vacation"), null, null));
        var saved = await created.Content.ReadFromJsonAsync<JsonElement>();
        saved.GetProperty("outcome").GetString().Should().Be("Published", saved.GetRawText());
        var workflowId = saved.GetProperty("workflow").GetProperty("id").GetGuid();
        var bundle = await client.GetByteArrayAsync($"api/workflows/bundle/export?ids={workflowId}");
        var replacement = await ReplaceHelperAsync(original, "vacation");
        using var upload = new MultipartFormDataContent { { new ByteArrayContent(bundle), "file", "bundle.zip" } };

        var imported = await client.PostAsync("api/workflows/bundle/import", upload);

        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());
        using var scope = factory.Services.CreateScope();
        var definitions = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowVersions
            .Where(version => version.WorkflowId != workflowId)
            .Select(version => version.DefinitionJson)
            .ToListAsync();
        definitions.Should().NotBeEmpty().And.AllSatisfy(definition =>
            definition.Should().Contain($"helper.{replacement:N}"));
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

    private async Task<Guid> ReplaceHelperAsync(Guid id, string name)
    {
        (await client.DeleteAsync($"api/helpers/{id}")).EnsureSuccessStatusCode();
        return await CreateHelperAsync(name, null);
    }

    private static string Nested(string helper)
    {
        object Start(string id) => new { id, blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } };
        object Edge(string id, string from, string to) => new { id, sourceNodeId = from, targetNodeId = to, mappings = new { } };
        object Canvas(object[] nodes, params object[] edges) => new { nodes, edges };

        return SeededWorkflow.WellFormed(JsonSerializer.Serialize(new
        {
            nodes = new[]
            {
                Start("start"),
                new
                {
                    id = "outer",
                    blockTypeId = "TryCatch",
                    configuration = new { },
                    subCanvases = new Dictionary<string, object>
                    {
                        ["Try"] = Canvas(
                            [
                                Start("tryIn"),
                                new { id = "inner", blockTypeId = "Expression", position = new { x = 0, y = 0 }, configuration = new { Expression = "expr:${helper." + helper + "}" } },
                            ],
                            Edge("t1", "tryIn", "inner")),
                        ["Catch"] = Canvas([Start("catchIn")]),
                        ["Finally"] = Canvas([Start("finIn")]),
                    },
                },
            },
            edges = new[] { Edge("c1", "start", "outer") },
        }));
    }

    private static string[] Messages(JsonElement saved) =>
        [.. saved.GetProperty("diagnostics").EnumerateArray().Select(diagnostic => diagnostic.GetProperty("message").GetString()!)];

    private async Task<JsonElement> CreateAsync(string definition, string name = "Brightness")
    {
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest(name, null, definition, null, Outputs));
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
