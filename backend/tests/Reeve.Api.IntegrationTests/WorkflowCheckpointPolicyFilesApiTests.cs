using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowCheckpointPolicyFilesApiTests
{
    private const string Definition =
        """{"nodes":[{"id":"in","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"m","blockTypeId":"Math","position":{"x":100,"y":0},"configuration":{"A":1,"B":2,"Op":"Add"}}],"edges":[{"id":"e","sourceNodeId":"in","targetNodeId":"m","mappings":{}}]}""";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowCheckpointPolicyFilesApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public static TheoryData<string?> PolicyValues => new() { null!, """{"mode":"EveryBlock"}""" };

    [Theory]
    [MemberData(nameof(PolicyValues))]
    public async Task An_export_file_that_carries_the_removed_member_is_imported(string? policy)
    {
        await factory.SeedHouseholdMemberAsync();
        var file = Export("Imported", policy);

        var validated = await client.PostAsJsonAsync("api/workflows/import/validate", file);
        var imported = await client.PostAsJsonAsync("api/workflows/import", new { definition = file });

        validated.StatusCode.Should().Be(HttpStatusCode.OK, await validated.Content.ReadAsStringAsync());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
    }

    [Theory]
    [MemberData(nameof(PolicyValues))]
    public async Task A_bundle_whose_file_carries_the_removed_member_is_imported(string? policy)
    {
        await factory.SeedHouseholdMemberAsync();
        using var content = WorkflowBundleApiTests.BundleUploadOf(("old", Export("Old", policy)));

        var response = await client.PostAsync("/api/workflows/bundle/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [MemberData(nameof(PolicyValues))]
    public async Task A_blueprint_file_that_carries_the_removed_member_is_installed(string? policy)
    {
        await factory.SeedHouseholdMemberAsync();
        var repoId = await SeedBlueprintAsync("old-blueprint", Export("Old blueprint", policy));

        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/old-blueprint/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_file_with_any_other_unknown_member_is_still_refused()
    {
        await factory.SeedHouseholdMemberAsync();
        var file = Export("Unknown", null);
        file["somethingElse"] = 1;
        using var bundle = WorkflowBundleApiTests.BundleUploadOf(("odd", file));

        var validated = await client.PostAsJsonAsync("api/workflows/import/validate", file);
        var imported = await client.PostAsJsonAsync("api/workflows/import", new { definition = file });
        var bundled = await client.PostAsync("/api/workflows/bundle/import", bundle);

        validated.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        imported.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        bundled.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_create_and_update_requests_refuse_the_member()
    {
        await factory.SeedHouseholdMemberAsync();
        var created = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest("Kept", null, Definition, null, null));
        var workflowId = (await created.Content.ReadCreatedWorkflowAsync()).Id;

        var create = await client.PostAsJsonAsync("api/workflows",
            new { name = "Second", definitionJson = Definition, checkpointPolicyJson = (string?)null });
        var update = await client.PutAsJsonAsync($"api/workflows/{workflowId}",
            new { name = "Kept", definitionJson = Definition, checkpointPolicyJson = (string?)null });

        create.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await create.Content.ReadAsStringAsync()).Should().Contain("checkpointPolicyJson");
        update.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await update.Content.ReadAsStringAsync()).Should().Contain("checkpointPolicyJson");
    }

    private static Dictionary<string, object?> Export(string name, string? policy) => new()
    {
        ["schemaVersion"] = "1.0",
        ["exportedAtUtc"] = DateTimeOffset.UtcNow,
        ["name"] = name,
        ["definitionJson"] = Definition,
        ["checkpointPolicyJson"] = policy,
    };

    private async Task<Guid> SeedBlueprintAsync(string blueprintId, object file)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var repoId = Guid.NewGuid();
        db.BlueprintRepositories.Add(new BlueprintRepository(repoId, "Old files", "https://github.com/test/blueprints",
            "main", "/", null, true, BlueprintTrustLevel.Community, TestAuthHandler.UserId, factory.Clock.UtcNow));
        var entry = new BlueprintCacheEntry(Guid.NewGuid(), repoId, blueprintId, "1.0.0", "sha256-abc123", false, factory.Clock.UtcNow);
        db.BlueprintCacheEntries.Add(entry);
        await db.SaveChangesAsync();

        var cache = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("blueprint-cache");
        var manifest = new
        {
            id = blueprintId, name = blueprintId, version = "1.0.0", file = $"{blueprintId}.json", checksum = "abc123",
            tags = Array.Empty<string>(), author = "Test", description = blueprintId,
        };
        await cache.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest)), options: null);
        await cache.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(file)), options: null);
        return repoId;
    }
}
