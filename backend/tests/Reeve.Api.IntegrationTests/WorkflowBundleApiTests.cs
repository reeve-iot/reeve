using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowBundleApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowBundleApiTests(ReeveApiFactory factory)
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
    }

    private static MultipartFormDataContent NonZipFile()
    {
        var content = new MultipartFormDataContent();
        var bytes = new ByteArrayContent(Encoding.UTF8.GetBytes("this is definitely not a zip archive"));
        bytes.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(bytes, "file", "bundle.zip");
        return content;
    }

    [Fact]
    public async Task ValidateBundle_with_non_zip_file_returns_bad_request()
    {
        using var content = NonZipFile();

        var response = await client.PostAsync("/api/workflows/bundle/validate", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ImportBundle_with_non_zip_file_returns_bad_request()
    {
        using var content = NonZipFile();

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ImportBundle_refuses_the_whole_bundle_with_the_diagnostics_of_the_workflow_that_does_not_compile()
    {
        await factory.SeedHouseholdMemberAsync();
        using var content = BundleUpload(
            ("runs", ValidDefinition),
            ("broken", """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"end","blockTypeId":"WorkflowOutput","position":{"x":0,"y":0},"configuration":{}}],"edges":[{"id":"e1","sourceNodeId":"start","targetNodeId":"end","mappings":{"Result":{"type":"literal","literalValue":"x"}}}]}"""));

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        using var body = JsonDocument.Parse(text);
        body.RootElement.GetProperty("diagnostics").EnumerateArray()
            .Select(d => d.GetProperty("ruleId").GetString())
            .Should().Contain("wire-port-unknown", "the reason reaches the caller in the response");
        var listed = await client.GetStringAsync("api/workflows");
        listed.Should().NotContain("\"runs\"", "the bundle is one transaction, refused whole");
    }

    private static string CallerOf(Guid callee) =>
        $$$"""{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"call","blockTypeId":"SubWorkflow","position":{"x":200,"y":0},"configuration":{"WorkflowId":"{{{callee}}}"}}],"edges":[{"id":"e1","sourceNodeId":"start","targetNodeId":"call","mappings":{}}]}""";

    [Fact]
    public async Task ImportBundle_imports_a_caller_listed_before_its_callee_and_points_it_at_the_callee_copy()
    {
        await factory.SeedHouseholdMemberAsync();
        var calleeSource = Guid.NewGuid();
        var callerSource = Guid.NewGuid();
        using var content = BundleUploadOf(
            new Dictionary<string, Guid> { ["caller"] = callerSource, ["callee"] = calleeSource },
            ("caller", Export("Caller", CallerOf(calleeSource))),
            ("callee", Export("Callee", ValidDefinition)));

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.Created, "a workflow the bundle carries is not a missing one");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("workflows").EnumerateArray()
            .Select(w => w.GetProperty("versionPublished").GetBoolean()).Should().Equal(true, true);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>();
        var workflows = await store.Workflows.Include(w => w.CurrentVersion).ToListAsync();
        var callee = workflows.Single(w => w.Name == "Callee");
        var caller = workflows.Single(w => w.Name == "Caller");
        caller.CurrentVersion!.DefinitionJson.Should().Contain(callee.Id.ToString("D"), "the call is remapped to the copy")
            .And.NotContain(calleeSource.ToString("D"));
    }

    private static string DefinitionOf(ReeveWorkflow.Core.Model.Workflow workflow) =>
        workflow.DraftVersion?.DefinitionJson ?? workflow.CurrentVersion!.DefinitionJson;

    private async Task<Dictionary<string, ReeveWorkflow.Core.Model.Workflow>> ImportedByNameAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>();
        return await store.Workflows.Include(w => w.CurrentVersion).Include(w => w.DraftVersion).ToDictionaryAsync(w => w.Name);
    }

    [Fact]
    public async Task ImportBundle_imports_two_workflows_that_call_each_other_and_points_each_at_the_others_copy()
    {
        await factory.SeedHouseholdMemberAsync();
        var (sourceA, sourceB) = (Guid.NewGuid(), Guid.NewGuid());
        using var content = BundleUploadOf(
            new Dictionary<string, Guid> { ["a"] = sourceA, ["b"] = sourceB },
            ("a", Export("Mutual A", CallerOf(sourceB))),
            ("b", Export("Mutual B", CallerOf(sourceA))));

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var imported = await ImportedByNameAsync();
        DefinitionOf(imported["Mutual A"]).Should().Contain(imported["Mutual B"].Id.ToString("D")).And.NotContain(sourceB.ToString("D"));
        DefinitionOf(imported["Mutual B"]).Should().Contain(imported["Mutual A"].Id.ToString("D")).And.NotContain(sourceA.ToString("D"));
        imported.Values.Should().NotBeEmpty().And.OnlyContain(w => w.CurrentVersionId == null, "a call cycle has no callee to publish first, so both stay drafts");
    }

    [Fact]
    public async Task ImportBundle_points_a_workflow_that_calls_itself_at_its_own_copy()
    {
        await factory.SeedHouseholdMemberAsync();
        var source = Guid.NewGuid();
        using var content = BundleUploadOf(
            new Dictionary<string, Guid> { ["loop"] = source },
            ("loop", Export("Self call", CallerOf(source))));

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var self = (await ImportedByNameAsync())["Self call"];
        DefinitionOf(self).Should().Contain(self.Id.ToString("D")).And.NotContain(source.ToString("D"),
            "on the host that exported it the old id is another workflow");
        self.CurrentVersionId.Should().BeNull("a workflow that calls itself has no published callee to publish against, so it stays a draft");
    }

    [Fact]
    public async Task ImportBundle_does_not_take_a_mention_of_a_sibling_id_in_text_for_a_call()
    {
        await factory.SeedHouseholdMemberAsync();
        var (sourceA, sourceB) = (Guid.NewGuid(), Guid.NewGuid());
        var mention = $$$"""{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"note","blockTypeId":"SendNotification","position":{"x":200,"y":0},"configuration":{"Title":"Note","Message":"see {{{sourceB}}}"}}],"edges":[{"id":"e1","sourceNodeId":"start","targetNodeId":"note","mappings":{}}]}""";
        using var content = BundleUploadOf(
            new Dictionary<string, Guid> { ["a"] = sourceA, ["b"] = sourceB },
            ("a", Export("Mentions", mention)),
            ("b", Export("Mentioned", CallerOf(sourceA))));

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var imported = await ImportedByNameAsync();
        DefinitionOf(imported["Mentions"]).Should().Contain(sourceB.ToString("D"), "text is not a call, so it is left as written");
        DefinitionOf(imported["Mentioned"]).Should().Contain(imported["Mentions"].Id.ToString("D"));
    }

    [Fact]
    public async Task ImportBundle_refuses_a_call_to_a_workflow_in_neither_the_bundle_nor_the_host_and_writes_nothing()
    {
        await factory.SeedHouseholdMemberAsync();
        var elsewhere = Guid.NewGuid();
        using var content = BundleUploadOf(("caller", Export("Caller", CallerOf(elsewhere))));

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(elsewhere.ToString("D"));
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>()
            .Workflows.CountAsync()).Should().Be(0, "a refused bundle leaves no workflow behind");
    }

    [Fact]
    public async Task ValidateBundle_does_not_report_a_callee_the_bundle_carries_as_missing()
    {
        await factory.SeedHouseholdMemberAsync();
        var calleeSource = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        using var content = BundleUploadOf(
            new Dictionary<string, Guid> { ["callee"] = calleeSource },
            ("caller", Export("Caller", CallerOf(calleeSource))),
            ("lost", Export("Lost", CallerOf(elsewhere))),
            ("callee", Export("Callee", ValidDefinition)));

        var response = await client.PostAsync("/api/workflows/bundle/validate", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var missing = body.RootElement.GetProperty("workflowValidations");
        missing.GetProperty("caller").GetProperty("missingWorkflowIds").GetArrayLength().Should().Be(0);
        missing.GetProperty("lost").GetProperty("missingWorkflowIds").EnumerateArray()
            .Select(id => id.GetString()).Should().Equal(elsewhere.ToString("D"));
    }

    [Fact]
    public async Task ImportBundle_refuses_a_duplicate_node_id_by_the_rule_and_the_id()
    {
        await factory.SeedHouseholdMemberAsync();
        using var content = BundleUpload(("twice", DuplicateNodeIdDefinition));

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("duplicate-node-id").And.Contain("'twice'")
            .And.NotContain("An item with the same key");
    }

    [Fact]
    public async Task ValidateImport_refuses_a_duplicate_node_id_by_the_rule_and_the_id()
    {
        await factory.SeedHouseholdMemberAsync();
        var export = new { schemaVersion = "1.0", exportedAtUtc = DateTimeOffset.UtcNow, name = "Twice", definitionJson = SeededWorkflow.WellFormed(DuplicateNodeIdDefinition) };

        var response = await client.PostAsync("/api/workflows/import/validate",
            new StringContent(JsonSerializer.Serialize(export), Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("duplicate-node-id").And.Contain("'twice'")
            .And.NotContain("An item with the same key");
    }

    [Fact]
    public async Task ImportWorkflow_refuses_a_duplicate_node_id_by_the_rule_and_the_id()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new
        {
            definition = new { schemaVersion = "1.0", exportedAtUtc = DateTimeOffset.UtcNow, name = "Twice", definitionJson = SeededWorkflow.WellFormed(DuplicateNodeIdDefinition) },
        };

        var response = await client.PostAsync("/api/workflows/import",
            new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("duplicate-node-id").And.Contain("'twice'")
            .And.NotContain("An item with the same key");
    }

    [Fact]
    public async Task ImportWorkflow_refuses_a_bare_Collection_port_type_with_its_hint()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new { definition = BareCollectionExport("BareCollection") };

        var response = await client.PostAsync("/api/workflows/import",
            new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json"));

        await ShouldRefuseTheBareCollectionAsync(response);
        await ShouldHaveNoWorkflowsAsync();
    }

    [Fact]
    public async Task ValidateImport_refuses_a_bare_Collection_port_type_with_its_hint()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsync("/api/workflows/import/validate",
            new StringContent(JsonSerializer.Serialize(BareCollectionExport("BareCollection")), Encoding.UTF8, "application/json"));

        await ShouldRefuseTheBareCollectionAsync(response);
    }

    [Theory]
    [InlineData("/api/workflows/bundle/validate")]
    [InlineData("/api/workflows/bundle/import")]
    public async Task Bundle_refuses_a_bare_Collection_port_type_with_its_hint(string door)
    {
        await factory.SeedHouseholdMemberAsync();
        using var content = BundleUploadOf(("fine", Export("fine", ValidDefinition)), ("bare", BareCollectionExport("bare")));

        var response = await client.PostAsync(door, content);

        await ShouldRefuseTheBareCollectionAsync(response);
        await ShouldHaveNoWorkflowsAsync();
    }

    private const string ValidDefinition = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"math","blockTypeId":"Math","position":{"x":100,"y":0},"configuration":{"A":1,"B":2,"Op":"Add"}}],"edges":[{"id":"e0","sourceNodeId":"start","targetNodeId":"math","mappings":{}}]}""";

    private static object Export(string name, string definitionJson, string? inputParametersJson = null) => new
    {
        schemaVersion = "1.0", exportedAtUtc = DateTimeOffset.UtcNow, name,
        definitionJson = SeededWorkflow.WellFormed(definitionJson), inputParametersJson,
    };

    private static object BareCollectionExport(string name) =>
        Export(name, ValidDefinition, """[{"name":"Items","type":"Collection"}]""");

    private static async Task ShouldRefuseTheBareCollectionAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Collection<T>", "the refusal names the spelling to write");
    }

    private async Task ShouldHaveNoWorkflowsAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.WorkflowStore().Workflows.CountAsync()).Should().Be(0, "the refusal comes before anything is written");
    }

    private const string DuplicateNodeIdDefinition =
        """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"twice","blockTypeId":"Math","configuration":{"A":1,"B":2},"position":{"x":0,"y":0}},{"id":"twice","blockTypeId":"Math","configuration":{"A":3,"B":4},"position":{"x":0,"y":0}}],"edges":[{"id":"e1","sourceNodeId":"start","targetNodeId":"twice","mappings":{}}]}""";

    [Fact]
    public async Task ImportBundle_into_a_folder_places_every_workflow_in_it_and_keeps_it_when_their_calls_are_pointed()
    {
        await factory.SeedHouseholdMemberAsync();
        var folder = await CreateFolderAsync();
        var (sourceA, sourceB) = (Guid.NewGuid(), Guid.NewGuid());
        using var content = BundleUploadOf(
            new Dictionary<string, Guid> { ["a"] = sourceA, ["b"] = sourceB },
            ("a", Export("Folder A", CallerOf(sourceB))),
            ("b", Export("Folder B", CallerOf(sourceA))),
            ("c", Export("Folder C", ValidDefinition)));
        content.Add(new StringContent(folder.ToString("D")), "folderId");

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var imported = await ImportedByNameAsync();
        imported.Should().HaveCount(3);
        imported.Values.Should().NotBeEmpty().And.OnlyContain(w => w.HostMetadata != null && w.HostMetadata["folderId"] == folder.ToString("D"),
            "the calls of A and B are pointed at the copies by a second save, which must carry the folder it already holds");
    }

    [Fact]
    public async Task ImportBundle_with_no_folder_field_places_nothing_in_a_folder()
    {
        await factory.SeedHouseholdMemberAsync();
        using var content = BundleUpload(("plain", ValidDefinition));

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        (await ImportedByNameAsync()).Values.Should().NotBeEmpty().And.OnlyContain(w => w.HostMetadata == null);
    }

    [Theory]
    [InlineData("not-a-folder", WorkflowFolderRefusalCodes.FolderMalformed)]
    [InlineData("{5f0f1c52-77c8-4a62-a1f2-6f3f9bb0a001}", WorkflowFolderRefusalCodes.FolderMalformed)]
    [InlineData("5f0f1c52-77c8-4a62-a1f2-6f3f9bb0a001", WorkflowFolderRefusalCodes.FolderNotFound)]
    public async Task ImportBundle_refuses_a_folder_that_is_no_id_or_is_not_the_callers_and_writes_nothing(string folder, string code)
    {
        await factory.SeedHouseholdMemberAsync();
        using var content = BundleUpload(("plain", ValidDefinition));
        content.Add(new StringContent(folder), "folderId");

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        using var body = JsonDocument.Parse(text);
        body.RootElement.GetProperty(ReeveWorkflow.Core.Execution.WorkflowStartRefusedException.ProblemExtension).GetString().Should().Be(code);
        (await ImportedByNameAsync()).Should().BeEmpty("a bundle is one transaction, refused whole");
    }

    [Fact]
    public async Task ImportBundle_back_into_the_home_it_came_from_answers_409_for_the_taken_scene_name_and_writes_nothing()
    {
        await factory.SeedHouseholdMemberAsync();
        using var first = BundleUpload(("exported", ValidDefinition));
        (await client.PostAsync("/api/workflows/bundle/import", first)).StatusCode.Should().Be(HttpStatusCode.Created);
        var workflowId = (await ImportedByNameAsync()).Values.Single().Id;
        var created = await client.PostAsJsonAsync("/api/scenes", new CreateSceneRequest("Evening", null, null, null, true, []));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var sceneId = (await created.Content.ReadFromJsonAsync<SceneResponse>())!.Id;
        var bundle = await client.GetByteArrayAsync($"/api/workflows/bundle/export?ids={workflowId}&sceneIds={sceneId}");
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bundle);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(file, "file", "bundle.zip");

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, text);
        using var body = JsonDocument.Parse(text);
        body.RootElement.GetProperty("detail").GetString().Should().Be("A scene with that name already exists.");
        (await ImportedByNameAsync()).Should().ContainSingle("a bundle is one transaction, refused whole");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.Scenes.CountAsync()).Should().Be(1);
    }

    private async Task<Guid> CreateFolderAsync()
    {
        using var answer = await client.PostAsJsonAsync("api/automation-folders", new CreateAutomationFolderRequest("Imports", null, null));
        return (await answer.Content.ReadFromJsonAsync<AutomationFolderResponse>())!.Id;
    }

    internal static MultipartFormDataContent BundleUpload(params (string Slug, string DefinitionJson)[] workflows) =>
        BundleUploadOf([.. workflows.Select(w => (w.Slug, Export(w.Slug, w.DefinitionJson)))]);

    internal static MultipartFormDataContent BundleUploadOf(params (string Slug, object File)[] workflows) =>
        BundleUploadOf(new Dictionary<string, Guid>(), workflows);

    private static MultipartFormDataContent BundleUploadOf(
        IReadOnlyDictionary<string, Guid> sourceIds, params (string Slug, object File)[] workflows)
    {
        using var zipBytes = new MemoryStream();
        using (var zip = new ZipArchive(zipBytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "manifest.json", new
            {
                schemaVersion = "1.0",
                name = "Bundle",
                createdAtUtc = DateTimeOffset.UtcNow,
                requiredPluginIds = Array.Empty<string>(),
                workflows = workflows.Select(w => new { slug = w.Slug, name = w.Slug, sourceId = sourceIds.TryGetValue(w.Slug, out var id) ? id : (Guid?)null }).ToArray(),
                scenes = Array.Empty<object>(),
            });
            foreach (var (slug, document) in workflows)
                Write(zip, $"workflows/{slug}.json", document);
        }

        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(zipBytes.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(file, "file", "bundle.zip");
        return content;
    }

    private static void Write(ZipArchive zip, string path, object document)
    {
        using var stream = zip.CreateEntry(path).Open();
        stream.Write(JsonSerializer.SerializeToUtf8Bytes(document));
    }
}
