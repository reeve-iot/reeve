using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BlueprintInstallValidationApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public BlueprintInstallValidationApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task InstallWithInputs_with_two_missing_required_inputs_names_both_in_the_error_body()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "two-required-inputs-bp", "1.0.0",
            name: "Two Required Inputs",
            contentJson: BuildWorkflowJsonWithTwoRequiredInputs("Two Required Inputs", "target_device", "target_room"));

        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/two-required-inputs-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Status.Should().Be(StatusCodes.Status400BadRequest);
        problem.Detail.Should().NotBeNullOrEmpty();
        problem.Detail!.Should().Contain("target_device");
        problem.Detail.Should().Contain("target_room");
        CountOccurrences(problem.Detail, "input.required").Should().BeGreaterThanOrEqualTo(2,
            "the error code is listed once per missing required input");
    }

    [Fact]
    public async Task InstallWithInputs_for_an_unknown_blueprint_answers_404()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/{Guid.NewGuid()}/nonexistent-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task InstallWithInputs_for_a_tampered_blueprint_answers_the_tampered_error_not_the_binding_errors()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "tampered-bp", "1.0.0",
            name: "Tampered Blueprint",
            isTampered: true,
            contentJson: BuildWorkflowJsonWithTwoRequiredInputs("Tampered Blueprint", "target_device", "target_room"));

        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/tampered-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Detail.Should().NotBeNullOrEmpty();
        problem.Detail!.Should().Contain("tampered");
        problem.Detail.Should().NotContain("input binding");
        problem.Detail.Should().NotContain("input.required");
    }

    private async Task<(Guid repoId, Guid entryId)> SeedRepositoryAndCacheEntryAsync(
        string blueprintId,
        string version,
        string name,
        string contentJson,
        bool isTampered = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var repoId = Guid.NewGuid();
        db.BlueprintRepositories.Add(new BlueprintRepository(
            repoId, "Test Repo", "https://github.com/test/blueprints", "main", "/",
            null, true, BlueprintTrustLevel.Community, TestAuthHandler.UserId, factory.Clock.UtcNow));

        var manifestEntry = new
        {
            id = blueprintId,
            name,
            version,
            file = $"{blueprintId}.json",
            checksum = "abc123",
            tags = Array.Empty<string>(),
            author = "Test Author",
            description = $"Description for {name}"
        };

        var entryId = Guid.NewGuid();
        var entry = new BlueprintCacheEntry(entryId, repoId, blueprintId, version, "sha256-abc123", isTampered, factory.Clock.UtcNow);
        db.BlueprintCacheEntries.Add(entry);
        await db.SaveChangesAsync();

        var cacheStorage = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("blueprint-cache");
        await cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestEntry)), options: null);
        await cacheStorage.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(contentJson), options: null);

        return (repoId, entryId);
    }

    private static string BuildWorkflowJsonWithTwoRequiredInputs(string blueprintName, string firstInputName, string secondInputName)
    {
        return $$"""
        {
          "schemaVersion": "1.0",
          "exportedAtUtc": "2026-04-28T10:00:00+00:00",
          "name": "{{blueprintName}}",
          "description": null,
          "definitionJson": "{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"}],\"edges\":[]}",
          "inputParametersJson": null,
          "outputParametersJson": null,
          "inputs": [
            {
              "name": "{{firstInputName}}",
              "label": "Target Device",
              "required": true,
              "selector": { "type": "device" }
            },
            {
              "name": "{{secondInputName}}",
              "label": "Target Room",
              "required": true,
              "selector": { "type": "room" }
            }
          ]
        }
        """;
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
