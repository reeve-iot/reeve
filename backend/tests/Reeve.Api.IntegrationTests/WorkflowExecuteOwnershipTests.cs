using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowExecuteOwnershipTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowExecuteOwnershipTests(ReeveApiFactory factory)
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

    private async Task<Guid> CreateOwnedWorkflowAsync()
    {
        await factory.SeedHouseholdMemberAsync();
        var created = await client.PostAsJsonAsync("/api/workflows",
            new CreateWorkflowRequest("Execute ownership wf", "x", SeededWorkflow.StartOnly, null, null));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await created.Content.ReadCreatedWorkflowAsync())!.Id;
    }

    [Fact]
    public async Task Execute_anotherUsersWorkflow_returns_404()
    {
        var workflowId = await CreateOwnedWorkflowAsync();

        var otherUserId = await factory.CreateUserAsync("execute-other", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = otherUserId;

        var response = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            because: "a non-owner must not be able to execute another user's workflow (BOLA)");
    }

    [Fact]
    public async Task Execute_with_no_request_body_at_all_still_runs()
    {
        var workflowId = await CreateOwnedWorkflowAsync();

        var response = await client.PostAsync($"/api/workflows/{workflowId}/execute", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "no body means the defaults — debug mode on, no input parameters — not a malformed request");
    }

    [Fact]
    public async Task Execute_ownWorkflow_still_succeeds()
    {
        var workflowId = await CreateOwnedWorkflowAsync();

        var response = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "the owner can still execute their own workflow — the ownership check must not break the happy path");
    }
}
