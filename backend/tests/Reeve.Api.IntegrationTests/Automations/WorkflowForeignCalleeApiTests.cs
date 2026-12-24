using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowForeignCalleeApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid owner = TestAuthHandler.UserId;
    private readonly string ownerName = TestAuthHandler.UserName;

    public WorkflowForeignCalleeApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        client = factory.CreateClient();
    }

    public void Dispose()
    {
        ActAsOwner();
        client.Dispose();
    }

    [Fact]
    public async Task A_call_of_another_users_workflow_is_refused_at_publish()
    {
        await factory.SeedHouseholdMemberAsync();
        await using var target = await LocalHttpTarget.StartAsync();
        var stranger = await factory.CreateUserAsync("callee-owner", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = stranger;
        TestAuthHandler.UserName = "callee-owner";
        var callee = await CreatePublishedAsync("Foreign callee", Callee(target));
        ActAsOwner();

        var response = await client.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest("Caller", null, Caller(callee), null, null));

        var caller = await response.Content.ReadCreatedDraftAsync();
        caller.CurrentVersionId.Should().BeNull("a call of a workflow the owner may not reference does not publish");
    }

    [Fact]
    public async Task A_start_that_calls_a_workflow_now_owned_by_another_user_is_refused_and_runs_nothing()
    {
        await factory.SeedHouseholdMemberAsync();
        await using var target = await LocalHttpTarget.StartAsync();
        var stranger = await factory.CreateUserAsync("callee-owner", SeedIds.HouseholdMemberRoleId);
        var callee = await CreatePublishedAsync("Callee", Callee(target));
        var caller = await CreatePublishedAsync("Caller", Caller(callee));
        await GiveAsync(callee, stranger);

        var refused = await client.PostAsJsonAsync($"api/workflows/{caller}/execute", new { });

        var answer = await refused.Content.ReadAsStringAsync();
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, answer);
        answer.Should().Contain(callee.ToString("D"), "the reason names the call that was refused");
        var runs = await client.GetFromJsonAsync<JsonElement>("api/workflows/executions");
        runs.GetArrayLength().Should().Be(0, runs.GetRawText());
        target.Authorizations.Should().BeEmpty("the callee never ran");

        await GiveAsync(callee, owner);
        (await client.PostAsJsonAsync($"api/workflows/{caller}/execute", new { })).EnsureSuccessStatusCode();
        target.Authorizations.Should().ContainSingle("the same call runs while the callee is the owner's");
    }

    private void ActAsOwner()
    {
        TestAuthHandler.UserId = owner;
        TestAuthHandler.UserName = ownerName;
    }

    private async Task GiveAsync(Guid workflowId, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var given = await db.Workflows.Where(workflow => workflow.Id == workflowId)
            .ExecuteUpdateAsync(update => update.SetProperty(workflow => workflow.CreatedByUserId, userId));
        given.Should().Be(1);
    }

    private async Task<Guid> CreatePublishedAsync(string name, string definition)
    {
        var response = await client.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest(name, null, definition, null, null));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadCreatedWorkflowAsync())!.Id;
    }

    private static string Callee(LocalHttpTarget target) => Graph(new
    {
        id = "call",
        blockTypeId = "HttpRequest",
        configuration = new { Url = target.UrlAt("127.0.0.1"), Method = "GET", ThrowOnFailure = true },
    });

    private static string Caller(Guid callee) => Graph(new
    {
        id = "call",
        blockTypeId = "SubWorkflow",
        configuration = new { WorkflowId = callee },
    });

    private static string Graph(object block) => SeededWorkflow.WellFormed(JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "in", blockTypeId = "WorkflowInput", configuration = new { } }, block },
        edges = new object[] { new { id = "c0", sourceNodeId = "in", targetNodeId = "call", mappings = new { } } },
    }));
}
