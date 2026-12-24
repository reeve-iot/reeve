using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowSecretHeaderApiTests
{
    private const string Plaintext = "Bearer s3cret-token-value";

    private readonly ReeveApiFactory factory;

    public WorkflowSecretHeaderApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task An_authorization_header_is_stored_protected_read_masked_kept_by_an_unchanged_save_and_sent_in_clear()
    {
        await using var echo = await LocalHttpTarget.StartAsync();
        using var client = factory.CreateClient();
        await factory.SeedHouseholdMemberAsync();

        var workflow = await CreateAsync(client, echo, "Secret header", Plaintext);

        var stored = await StoredAuthorizationAsync(workflow.Id);
        stored.Should().StartWith("enc:").And.NotContain("s3cret");
        HeaderOf(workflow.DefinitionJson).Should().Be("***");
        var read = (await client.GetFromJsonAsync<WorkflowResponse>($"api/workflows/{workflow.Id}"))!;
        HeaderOf(read.DefinitionJson).Should().Be("***");

        var resaved = await client.PutAsJsonAsync($"api/workflows/{workflow.Id}",
            new UpdateWorkflowRequest("Secret header", null, read.DefinitionJson, null, null));
        resaved.EnsureSuccessStatusCode();
        (await StoredAuthorizationAsync(workflow.Id)).Should().Be(stored);

        (await client.PostAsJsonAsync($"api/workflows/{workflow.Id}/execute", new { })).EnsureSuccessStatusCode();
        echo.Authorizations.Should().Equal(Plaintext);
    }

    [Fact]
    public async Task A_protected_value_read_from_another_workflow_cannot_be_saved_into_this_one()
    {
        await using var echo = await LocalHttpTarget.StartAsync();
        using var client = factory.CreateClient();
        await factory.SeedHouseholdMemberAsync();
        var first = await CreateAsync(client, echo, "First", Plaintext);
        var foreign = await StoredAuthorizationAsync(first.Id);

        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("Second", null, SeededWorkflow.WellFormed(Definition(echo, foreign)), null, null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(foreign);
        (await client.GetStringAsync("api/workflows")).Should().NotContain("Second");
    }

    [Fact]
    public async Task A_protected_value_planted_in_another_workflows_stored_version_does_not_reveal_and_sends_nothing()
    {
        await using var echo = await LocalHttpTarget.StartAsync();
        using var client = factory.CreateClient();
        await factory.SeedHouseholdMemberAsync();
        var first = await CreateAsync(client, echo, "First", Plaintext);
        var second = await CreateAsync(client, echo, "Second", "Bearer another-token");
        var foreign = await StoredAuthorizationAsync(first.Id);
        var own = await StoredAuthorizationAsync(second.Id);
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore();
            var version = await store.WorkflowVersions.AsNoTracking().Where(v => v.WorkflowId == second.Id)
                .OrderByDescending(v => v.VersionNumber).FirstAsync();
            var planted = version.DefinitionJson.Replace(own, foreign, StringComparison.Ordinal);
            await store.WorkflowVersions.Where(v => v.Id == version.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(v => v.DefinitionJson, planted));
        }

        (await client.PostAsJsonAsync($"api/workflows/{second.Id}/execute", new { })).EnsureSuccessStatusCode();

        using (var scope = factory.Services.CreateScope())
        {
            var log = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore()
                .WorkflowExecutionLogs.AsNoTracking().SingleAsync(entry => entry.WorkflowId == second.Id);
            log.Status.Should().Be(WorkflowExecutionStatus.Failed);
            log.ErrorMessage.Should().Contain("holds a secret that could not be revealed");
        }

        echo.Authorizations.Should().BeEmpty();
    }

    private static async Task<WorkflowResponse> CreateAsync(HttpClient client, LocalHttpTarget echo, string name, string authorization)
    {
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest(name, null, SeededWorkflow.WellFormed(Definition(echo, authorization)), null, null));
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadCreatedWorkflowAsync();
    }

    private static string Definition(LocalHttpTarget echo, string authorization) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
            new
            {
                id = "http1",
                blockTypeId = "HttpRequest",
                configuration = new
                {
                    Url = echo.UrlAt("127.0.0.1"),
                    Method = "GET",
                    ThrowOnFailure = true,
                    Headers = new Dictionary<string, string> { ["Authorization"] = authorization },
                },
            },
        },
        edges = new object[]
        {
            new { id = "c1", sourceNodeId = "in1", targetNodeId = "http1", mappings = new { } },
        },
    });

    private static string? HeaderOf(string definitionJson) =>
        (string?)JsonNode.Parse(definitionJson)!["nodes"]!.AsArray().OfType<JsonObject>()
            .Single(node => (string?)node["id"] == "http1")["configuration"]!["Headers"]!["Authorization"];

    private async Task<string> StoredAuthorizationAsync(Guid workflowId)
    {
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore();
        var version = await store.WorkflowVersions.AsNoTracking().Where(v => v.WorkflowId == workflowId)
            .OrderByDescending(v => v.VersionNumber).FirstAsync();
        return HeaderOf(version.DefinitionJson)!;
    }
}
