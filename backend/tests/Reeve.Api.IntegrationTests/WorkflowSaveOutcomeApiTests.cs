using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.ObjectStorage;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowSaveOutcomeApiTests : IDisposable
{
    private static readonly string Compiles = Graph("in");
    private static readonly string CompilesToo = Graph("in2");
    private const string DoesNotCompile = "{\"nodes\":[{\"id\":\"in1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},"
        + "{\"id\":\"n1\",\"blockTypeId\":\"Math\",\"position\":{\"x\":200,\"y\":0},\"configuration\":{\"A\":\"expr:${parameter.missing}\",\"B\":2,\"Op\":\"Add\"}}],"
        + "\"edges\":[{\"id\":\"c0\",\"sourceNodeId\":\"in1\",\"targetNodeId\":\"n1\",\"mappings\":{}}]}";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly List<(string Door, WorkflowSaveOutcome Outcome)> seen = [];

    public WorkflowSaveOutcomeApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => factory.Clock.Reset();

    [Fact]
    public async Task Every_door_answers_each_outcome_it_reaches_so_that_no_two_outcomes_read_alike()
    {
        await factory.SeedHouseholdMemberAsync();

        var a = (await SeeAsync("create", client, Post(client, "api/workflows", Create("A", Compiles)), WorkflowSaveOutcome.Published)).WorkflowId;
        await SeeAsync("create", client, Post(client, "api/workflows", Create("B", DoesNotCompile)), WorkflowSaveOutcome.DraftDoesNotCompile);
        await SeeAsync("import", client, Post(client, "api/workflows/import", Import("I1", Compiles)), WorkflowSaveOutcome.Published);
        await SeeRefusedAsync(Post(client, "api/workflows/import", Import("I2", DoesNotCompile)));

        await SeeAsync("update", client, Put(client, a, Update("A", CompilesToo, autoPublish: true)), WorkflowSaveOutcome.Published);
        var current = await GetAsync(a);
        await SeeAsync("update", client, Put(client, a, Update("A renamed", current, autoPublish: true)), WorkflowSaveOutcome.Unchanged);
        await SeeAsync("update", client, Put(client, a, Update("A renamed", current, autoPublish: true)), WorkflowSaveOutcome.Unchanged);
        using (var folder = await client.PostAsJsonAsync("api/automation-folders", new CreateAutomationFolderRequest("Moved", null, null)))
        {
            var folderId = (await folder.Content.ReadFromJsonAsync<AutomationFolderResponse>())!.Id;
            await SeeAsync("update", client, Put(client, a, Update("A renamed", current, autoPublish: true) with { HostMetadata = new Dictionary<string, string> { ["folderId"] = folderId.ToString("D") } }),
                WorkflowSaveOutcome.Unchanged);
        }
        await SeeAsync("update", client, Put(client, a, Update("A", Compiles, autoPublish: false)), WorkflowSaveOutcome.DraftCompiles);
        var draft = await SeeAsync("update", client, Put(client, a, Update("A", DoesNotCompile, autoPublish: false)),
            WorkflowSaveOutcome.DraftDoesNotCompile);
        var stored = (await client.GetFromJsonAsync<WorkflowVersionResponse>($"api/workflows/{a}/versions/{draft.VersionNumber}"))!;
        await SeeAsync("update", client, Put(client, a, new UpdateWorkflowRequest("A again", null, stored.DefinitionJson,
            stored.InputParametersJson, stored.OutputParametersJson, AutoPublish: false)), WorkflowSaveOutcome.DraftUnchanged);
        await SeeAsync("update", client, Put(client, a, new UpdateWorkflowRequest("A again", null, stored.DefinitionJson,
            stored.InputParametersJson, stored.OutputParametersJson, AutoPublish: true)), WorkflowSaveOutcome.DraftDoesNotCompile);
        await SeeAsync("update", client, Put(client, a, Update("A", current, autoPublish: true)), WorkflowSaveOutcome.Unchanged);

        var bundle = await SeeBundleAsync(client, [WorkflowSaveOutcome.Published], ("runs", Compiles));
        using (var brokenBundle = WorkflowBundleApiTests.BundleUpload(("broken", DoesNotCompile)))
            await SeeRefusedAsync(client.PostAsync("/api/workflows/bundle/import", brokenBundle));
        await SeeInstallAsync(client, "installs", WorkflowSaveOutcome.Published);

        var fault = new PromoteFault();
        await using (var faulting = factory.ReplicaWith(new CompileGate(), fault))
        {
            using var faultingClient = faulting.CreateClient();
            fault.Arm();
            await SeeAsync("create", faultingClient, Post(faultingClient, "api/workflows", Create("C", Compiles)), WorkflowSaveOutcome.PublishDeferred);
            await SeeAsync("import", faultingClient, Post(faultingClient, "api/workflows/import", Import("I3", Compiles)), WorkflowSaveOutcome.PublishDeferred);
            await SeeAsync("update", faultingClient, Put(faultingClient, a, Update("A", Compiles, autoPublish: true)),
                WorkflowSaveOutcome.PublishDeferred);
            await SeeBundleAsync(faultingClient, [WorkflowSaveOutcome.PublishDeferred], ("deferred", Compiles));
            await SeeInstallAsync(faultingClient, "deferred-install", WorkflowSaveOutcome.PublishDeferred);
            fault.Disarm();
        }

        await SeeOvertakenDraftSaveAsync(bundle[0]);

        seen.Select(s => s.Outcome).Distinct().Should().BeEquivalentTo(Enum.GetValues<WorkflowSaveOutcome>(),
            "every outcome is reached by some door: {0}", string.Join(", ", seen));
    }

    [Fact]
    public async Task A_node_id_or_block_type_id_past_the_node_logs_column_comes_back_as_the_librarys_refusal()
    {
        await factory.SeedHouseholdMemberAsync();
        var overLong = new string('n', 101);

        using var byNodeId = await client.PostAsJsonAsync("api/workflows",
            Create("Long node id", $"{{\"nodes\":[{{\"id\":\"{overLong}\",\"blockTypeId\":\"WorkflowInput\",\"position\":{{\"x\":0,\"y\":0}},\"configuration\":{{}}}}],\"edges\":[]}}"));
        using var byBlockType = await client.PostAsJsonAsync("api/workflows",
            Create("Long block type", $"{{\"nodes\":[{{\"id\":\"in\",\"blockTypeId\":\"{overLong}\",\"position\":{{\"x\":0,\"y\":0}},\"configuration\":{{}}}}],\"edges\":[]}}"));

        (await RefusalRulesAsync(byNodeId)).Should().Contain("node-id-too-long");
        (await RefusalRulesAsync(byBlockType)).Should().Contain("block-type-id-too-long");
    }

    [Fact]
    public async Task A_save_still_carrying_folderId_is_refused_and_the_stored_workflow_keeps_its_folder()
    {
        await factory.SeedHouseholdMemberAsync();
        using var folderAnswer = await client.PostAsJsonAsync("api/automation-folders", new CreateAutomationFolderRequest("Kept", null, null));
        var folderId = (await folderAnswer.Content.ReadFromJsonAsync<AutomationFolderResponse>())!.Id.ToString("D");
        var kept = new Dictionary<string, string> { ["folderId"] = folderId };
        using var created = await client.PostAsJsonAsync("api/workflows", Create("Kept", Compiles) with { HostMetadata = kept });
        var workflowId = (await created.Content.ReadFromJsonAsync<CreateWorkflowResponse>())!.Workflow.Id;
        var before = await GetAsync(workflowId);
        before.HostMetadata.Should().BeEquivalentTo(kept);

        using var update = await client.PutAsJsonAsync($"api/workflows/{workflowId}",
            new { name = "Renamed", definitionJson = CompilesToo, folderId });
        using var create = await client.PostAsJsonAsync("api/workflows", new { name = "Second", definitionJson = Compiles, folderId });

        update.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await update.Content.ReadAsStringAsync()).Should().Contain("folderId");
        create.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await create.Content.ReadAsStringAsync()).Should().Contain("folderId");
        (await GetAsync(workflowId)).Should().BeEquivalentTo(before);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>();
        (await store.Workflows.CountAsync()).Should().Be(1);
    }

    private static async Task<string[]> RefusalRulesAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<CreateWorkflowResponse>();
        body!.Outcome.Should().Be(WorkflowSaveOutcome.DraftDoesNotCompile);
        return [.. body.Diagnostics.Select(d => d.RuleId)];
    }

    private async Task SeeOvertakenDraftSaveAsync(Guid workflowId)
    {
        await SeeAsync("update", client, Put(client, workflowId, Update("runs", Variant(3), autoPublish: false)), WorkflowSaveOutcome.DraftCompiles);
        CompileGate[] gates = [new(), new()];
        await using var held = factory.ReplicaWith(gates[0]);
        await using var overtaking = factory.ReplicaWith(gates[1]);
        using var heldClient = held.CreateClient();
        using var overtakingClient = overtaking.CreateClient();

        gates[0].Arm();
        var heldSave = heldClient.PutAsJsonAsync($"api/workflows/{workflowId}", Update("runs", Variant(4), autoPublish: false));
        (await gates[0].Reached.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeTrue();
        await SeeAsync("update", overtakingClient, Put(overtakingClient, workflowId, Update("runs", Variant(5), autoPublish: false)),
            WorkflowSaveOutcome.DraftCompiles);
        gates[0].Release();
        await SeeAsync("update", heldClient, heldSave, WorkflowSaveOutcome.DraftNotJudged);
    }

    private async Task<Answer> SeeAsync(
        string door, HttpClient caller, Task<HttpResponseMessage> request, WorkflowSaveOutcome expected)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        var faulted = expected == WorkflowSaveOutcome.PublishDeferred && door is "create" or "import" or "update";
        response.StatusCode.Should().Be(
            faulted ? HttpStatusCode.ServiceUnavailable : door == "update" ? HttpStatusCode.OK : HttpStatusCode.Created, body);
        using var json = JsonDocument.Parse(body);
        var answer = await CheckAsync(door, caller, json.RootElement, json.RootElement.GetProperty("workflow").GetProperty("id").GetGuid(), expected);
        if (faulted)
            response.Headers.RetryAfter.Should().NotBeNull("a publish owed after a fault says when to try it");
        return answer;
    }

    private static async Task SeeRefusedAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("diagnostics").GetArrayLength().Should().BeGreaterThan(0, body);
    }

    private async Task<IReadOnlyList<Guid>> SeeBundleAsync(
        HttpClient caller, WorkflowSaveOutcome[] expected, params (string Slug, string DefinitionJson)[] workflows)
    {
        using var content = WorkflowBundleApiTests.BundleUpload(workflows);
        using var response = await caller.PostAsync("/api/workflows/bundle/import", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        using var json = JsonDocument.Parse(body);
        var entries = json.RootElement.GetProperty("workflows").EnumerateArray().ToList();
        entries.Should().HaveCount(expected.Length);
        var ids = new List<Guid>();
        for (var i = 0; i < expected.Length; i++)
        {
            var id = entries[i].GetProperty("workflowId").GetGuid();
            await CheckAsync("bundle import", caller, entries[i], id, expected[i]);
            ids.Add(id);
        }

        return ids;
    }

    private async Task SeeInstallAsync(HttpClient caller, string blueprintId, WorkflowSaveOutcome expected)
    {
        var repoId = await SeedBlueprintAsync(blueprintId, Compiles);
        using var response = await caller.PostAsJsonAsync($"/api/blueprints/{repoId}/{blueprintId}/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        await CheckAsync("blueprint install", caller, json.RootElement, json.RootElement.GetProperty("workflowId").GetGuid(), expected);
    }

    private async Task<Answer> CheckAsync(
        string door, HttpClient caller, JsonElement answer, Guid workflowId, WorkflowSaveOutcome expected)
    {
        var outcome = Enum.Parse<WorkflowSaveOutcome>(answer.GetProperty("outcome").GetString()!);
        outcome.Should().Be(expected, "{0} answered {1}", door, answer);
        seen.Add((door, outcome));

        var versionId = answer.GetProperty("versionId") is { ValueKind: JsonValueKind.String } id ? id.GetGuid() : (Guid?)null;
        var versionNumber = answer.GetProperty("versionNumber") is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : (int?)null;
        answer.GetProperty("versionPublished").GetBoolean().Should().Be(outcome == WorkflowSaveOutcome.Published);
        answer.GetProperty("publishDeferred").GetBoolean().Should().Be(outcome == WorkflowSaveOutcome.PublishDeferred);
        (answer.GetProperty("diagnostics").GetArrayLength() > 0).Should().Be(outcome == WorkflowSaveOutcome.DraftDoesNotCompile);
        var wroteNothing = outcome is WorkflowSaveOutcome.Unchanged or WorkflowSaveOutcome.DraftUnchanged;
        (versionId is null).Should().Be(wroteNothing, "a version id is named exactly when text was written");
        (versionNumber is null).Should().Be(wroteNothing);

        var after = (await caller.GetFromJsonAsync<WorkflowResponse>($"api/workflows/{workflowId}"))!;
        switch (outcome)
        {
            case WorkflowSaveOutcome.Published:
                after.CurrentVersionId.Should().Be(versionId);
                after.DraftVersionId.Should().BeNull();
                break;
            case WorkflowSaveOutcome.Unchanged:
                after.DraftVersionId.Should().BeNull("nothing is left to publish");
                break;
            case WorkflowSaveOutcome.DraftUnchanged:
                after.DraftVersionId.Should().NotBeNull();
                break;
            default:
                after.DraftVersionId.Should().Be(versionId);
                (after.CurrentVersionId == versionId).Should().BeFalse("the draft is not the current version");
                break;
        }

        return new Answer(workflowId, versionId, versionNumber);
    }

    private sealed record Answer(Guid WorkflowId, Guid? VersionId, int? VersionNumber);

    private static Task<HttpResponseMessage> Post<T>(HttpClient caller, string path, T body) => caller.PostAsJsonAsync(path, body);

    private static Task<HttpResponseMessage> Put(HttpClient caller, Guid workflowId, UpdateWorkflowRequest body) =>
        caller.PutAsJsonAsync($"api/workflows/{workflowId}", body);

    private static string Variant(int n) => Graph($"in{n}");

    private static string Graph(string start) =>
        $"{{\"nodes\":[{{\"id\":\"{start}\",\"blockTypeId\":\"WorkflowInput\",\"position\":{{\"x\":0,\"y\":0}},\"configuration\":{{}}}},"
        + "{\"id\":\"math\",\"blockTypeId\":\"Math\",\"position\":{\"x\":100,\"y\":0},\"configuration\":{\"A\":1,\"B\":2,\"Op\":\"Add\"}}],"
        + $"\"edges\":[{{\"id\":\"e0\",\"sourceNodeId\":\"{start}\",\"targetNodeId\":\"math\",\"mappings\":{{}}}}]}}";

    private async Task<WorkflowResponse> GetAsync(Guid workflowId) =>
        (await client.GetFromJsonAsync<WorkflowResponse>($"api/workflows/{workflowId}"))!;

    private static CreateWorkflowRequest Create(string name, string definition) => new(name, null, definition, null, null);

    private static WorkflowImportRequest Import(string name, string definition) =>
        new(new WorkflowExportDto("1.0", DateTimeOffset.UtcNow, name, null, definition, null, null, null, null), null, null, null, null);

    private static UpdateWorkflowRequest Update(string name, string definition, bool autoPublish) =>
        new(name, null, definition, null, null, AutoPublish: autoPublish);

    private static UpdateWorkflowRequest Update(string name, WorkflowResponse current, bool autoPublish) =>
        new(name, null, current.DefinitionJson, current.InputParametersJson, current.OutputParametersJson, AutoPublish: autoPublish);

    private async Task<Guid> SeedBlueprintAsync(string blueprintId, string definition)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var repoId = Guid.NewGuid();
        db.BlueprintRepositories.Add(new BlueprintRepository(repoId, $"Repo {blueprintId}", "https://github.com/test/blueprints",
            "main", "/", null, true, BlueprintTrustLevel.Community, TestAuthHandler.UserId, factory.Clock.UtcNow));
        var entry = new BlueprintCacheEntry(Guid.NewGuid(), repoId, blueprintId, "1.0.0", "sha256-abc123", false, factory.Clock.UtcNow);
        db.BlueprintCacheEntries.Add(entry);
        await db.SaveChangesAsync();

        var cache = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("blueprint-cache");
        var manifest = new
        {
            id = blueprintId, name = blueprintId, version = "1.0.0", file = $"{blueprintId}.json", checksum = "abc123",
            tags = Array.Empty<string>(), author = "Test Author", description = blueprintId,
        };
        await cache.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest)), options: null);
        var content = new WorkflowExportDto("1.0", factory.Clock.UtcNow, blueprintId, null, definition, null, null);
        await cache.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(content)), options: null);
        return repoId;
    }
}
