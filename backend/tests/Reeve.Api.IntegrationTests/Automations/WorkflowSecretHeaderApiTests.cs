using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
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
        var echo = new EchoHandler();
        using var host = HostWith(echo);
        using var client = host.CreateClient();
        await factory.SeedHouseholdMemberAsync();

        var workflow = await CreateAsync(client, "Secret header", Plaintext);

        var stored = await StoredAuthorizationAsync(host, workflow.Id);
        stored.Should().StartWith("enc:").And.NotContain("s3cret");
        HeaderOf(workflow.DefinitionJson).Should().Be("***");
        var read = (await client.GetFromJsonAsync<WorkflowResponse>($"api/workflows/{workflow.Id}"))!;
        HeaderOf(read.DefinitionJson).Should().Be("***");

        var resaved = await client.PutAsJsonAsync($"api/workflows/{workflow.Id}",
            new UpdateWorkflowRequest("Secret header", null, read.DefinitionJson, null, null));
        resaved.EnsureSuccessStatusCode();
        (await StoredAuthorizationAsync(host, workflow.Id)).Should().Be(stored);

        await host.Services.GetRequiredService<IWorkflowEngine>().ExecuteAsync(workflow.Id, fire: null, inputParameters: null);
        echo.Authorization.Should().Be(Plaintext);
    }

    [Fact]
    public async Task A_protected_value_read_from_another_workflow_cannot_be_saved_into_this_one()
    {
        var echo = new EchoHandler();
        using var host = HostWith(echo);
        using var client = host.CreateClient();
        await factory.SeedHouseholdMemberAsync();
        var first = await CreateAsync(client, "First", Plaintext);
        var foreign = await StoredAuthorizationAsync(host, first.Id);

        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("Second", null, SeededWorkflow.WellFormed(Definition(foreign)), null, null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(foreign);
        (await client.GetStringAsync("api/workflows")).Should().NotContain("Second");
    }

    [Fact]
    public async Task A_protected_value_planted_in_another_workflows_stored_version_does_not_reveal_and_sends_nothing()
    {
        var echo = new EchoHandler();
        using var host = HostWith(echo);
        using var client = host.CreateClient();
        await factory.SeedHouseholdMemberAsync();
        var first = await CreateAsync(client, "First", Plaintext);
        var second = await CreateAsync(client, "Second", "Bearer another-token");
        var foreign = await StoredAuthorizationAsync(host, first.Id);
        var own = await StoredAuthorizationAsync(host, second.Id);
        using (var scope = host.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore();
            var version = await store.WorkflowVersions.AsNoTracking().Where(v => v.WorkflowId == second.Id)
                .OrderByDescending(v => v.VersionNumber).FirstAsync();
            var planted = version.DefinitionJson.Replace(own, foreign, StringComparison.Ordinal);
            await store.WorkflowVersions.Where(v => v.Id == version.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(v => v.DefinitionJson, planted));
        }

        var run = () => host.Services.GetRequiredService<IWorkflowEngine>().ExecuteAsync(second.Id, fire: null, inputParameters: null);

        var failure = (await run.Should().ThrowAsync<WorkflowNodeExecutionException>()).Which;
        failure.InnerException.Should().BeAssignableTo<IWorkflowCodedException>()
            .Which.Code.Should().Be(WorkflowErrorCodes.SecretUnresolved);
        echo.Requests.Should().Be(0);
    }

    private WebApplicationFactory<Program> HostWith(EchoHandler echo) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient("workflow-http-request").ConfigurePrimaryHttpMessageHandler(() => echo)));

    private static async Task<WorkflowResponse> CreateAsync(HttpClient client, string name, string authorization)
    {
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest(name, null, SeededWorkflow.WellFormed(Definition(authorization)), null, null));
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadCreatedWorkflowAsync();
    }

    private static string Definition(string authorization) => JsonSerializer.Serialize(new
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
                    Url = "http://secret-echo.invalid/echo",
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

    private static async Task<string> StoredAuthorizationAsync(WebApplicationFactory<Program> host, Guid workflowId)
    {
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore();
        var version = await store.WorkflowVersions.AsNoTracking().Where(v => v.WorkflowId == workflowId)
            .OrderByDescending(v => v.VersionNumber).FirstAsync();
        return HeaderOf(version.DefinitionJson)!;
    }

    private sealed class EchoHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Authorization = request.Headers.TryGetValues("Authorization", out var values) ? string.Join(",", values) : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }
    }
}
