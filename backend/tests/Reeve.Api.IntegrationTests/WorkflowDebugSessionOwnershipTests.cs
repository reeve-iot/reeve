using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowDebugSessionOwnershipTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowDebugSessionOwnershipTests(ReeveApiFactory factory)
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
            new CreateWorkflowRequest("Debug session ownership wf", "x", SeededWorkflow.StartOnly, null, null));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await created.Content.ReadCreatedWorkflowAsync())!.Id;
    }

    [Fact]
    public async Task CreateDebugSession_forAnotherUsersWorkflow_returns_404()
    {
        var workflowId = await CreateOwnedWorkflowAsync();

        var otherUserId = await factory.CreateUserAsync("debug-other", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = otherUserId;

        var response = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/debug-sessions", new { });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            because: "a non-owner must not be able to start a debug session over another user's workflow (BOLA)");
    }

    [Fact]
    public async Task CreateDebugSession_forOwnWorkflow_still_succeeds()
    {
        var workflowId = await CreateOwnedWorkflowAsync();

        var response = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/debug-sessions", new { });

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            because: "the owner can still start a debug session over their own workflow");
    }
}
