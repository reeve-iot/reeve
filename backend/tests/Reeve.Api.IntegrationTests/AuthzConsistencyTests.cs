using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AuthzConsistencyTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public AuthzConsistencyTests(ReeveApiFactory factory)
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
        factory.Clock.Reset();
    }

    [Fact]
    public async Task AdminExecutions_WithOnlyAutomationsManage_Returns403()
    {
        await factory.SeedHouseholdMemberAsync();

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.AuditView);

        var response = await client.GetAsync("/api/workflows/executions");

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "the admin-executions endpoint must require audit.view, not just automations.manage");
    }

    [Fact]
    public async Task AdminExecutionDetail_WithOnlyAutomationsManage_Returns403()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.AuditView);

        var response = await client.GetAsync($"/api/workflows/executions/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "admin execution detail must require audit.view");
    }

    [Fact]
    public async Task AdminExecutions_WithAuditView_Returns200()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/workflows/executions");

        response.StatusCode.Should().Be(
            HttpStatusCode.OK,
            "a user with audit.view must be able to reach the admin executions endpoint");
    }

    [Fact]
    public async Task GetExecutions_ForAnotherUsersWorkflow_Returns404()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync("User1 Workflow");

        var user2Id = await factory.CreateUserAsync("authz-consistency-user2-exec", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = user2Id;

        var foreign = await client.GetAsync($"/api/workflows/{workflowId}/executions");
        var nonexistent = await client.GetAsync($"/api/workflows/{Guid.NewGuid()}/executions");

        foreign.StatusCode.Should().Be(
            HttpStatusCode.NotFound,
            "execution history for another user's workflow must not leak existence — 404, never 200 or 403");
        nonexistent.StatusCode.Should().Be(
            HttpStatusCode.NotFound,
            "a foreign workflow and a non-existent one must be indistinguishable to a non-owner");
    }

    [Fact]
    public async Task GetExecutions_ForOwnWorkflow_Returns200()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync("My Own Workflow");

        var response = await client.GetAsync($"/api/workflows/{workflowId}/executions");

        response.StatusCode.Should().Be(
            HttpStatusCode.OK,
            "automations.manage user must be able to read execution history for their own workflow");
    }

    [Fact]
    public async Task GetVersions_ForAnotherUsersWorkflow_Returns404()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync("User1 Private WF");

        var user2Id = await factory.CreateUserAsync("authz-consistency-user2-vers", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = user2Id;

        var foreign = await client.GetAsync($"/api/workflows/{workflowId}/versions");
        var nonexistent = await client.GetAsync($"/api/workflows/{Guid.NewGuid()}/versions");

        foreign.StatusCode.Should().Be(
            HttpStatusCode.NotFound,
            "a foreign workflow's versions must return 404, not 403 (no existence leak)");
        nonexistent.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "a foreign workflow and a non-existent one must be indistinguishable");
    }

    [Fact]
    public async Task GetVersion_ForAnotherUsersWorkflow_Returns404()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync("User1 Private WF v2");

        var user2Id = await factory.CreateUserAsync("authz-consistency-user2-versnum", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = user2Id;

        var response = await client.GetAsync($"/api/workflows/{workflowId}/versions/1");

        response.StatusCode.Should().Be(
            HttpStatusCode.NotFound,
            "a foreign workflow version must return 404, not 403");
    }

    private async Task<Guid> CreateWorkflowAsync(string name)
    {
        var response = await client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest(name, null, SeededWorkflow.StartOnly, null, null));
        response.StatusCode.Should().Be(HttpStatusCode.Created,
            $"Failed to create test workflow '{name}'");
        var workflow = await response.Content.ReadCreatedWorkflowAsync();
        return workflow!.Id;
    }
}
