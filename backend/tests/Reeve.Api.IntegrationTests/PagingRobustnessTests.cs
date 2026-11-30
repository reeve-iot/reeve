using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PagingRobustnessTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public PagingRobustnessTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    [Theory]
    [InlineData("page=-1&pageSize=-5")]
    [InlineData("page=2147483647&pageSize=2147483647")]
    public async Task WorkflowVersions_hostilePaging_doesNotReturn500(string query)
    {
        await factory.SeedHouseholdMemberAsync();
        var created = await client.PostAsJsonAsync("/api/workflows",
            new CreateWorkflowRequest("paging-wf", null, SeededWorkflow.StartOnly, null, null));
        var id = (await created.Content.ReadCreatedWorkflowAsync())!.Id;

        var resp = await client.GetAsync($"/api/workflows/{id}/versions?{query}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"hostile paging '{query}' must be clamped, not 500");
    }

    [Theory]
    [InlineData("page=-1&pageSize=-5")]
    [InlineData("page=2147483647&pageSize=2147483647")]
    public async Task WorkflowExecutions_hostilePaging_doesNotReturn500(string query)
    {
        await factory.SeedHouseholdMemberAsync();

        var resp = await client.GetAsync($"/api/workflows/executions?{query}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"hostile paging '{query}' must be clamped, not 500");
    }

    [Theory]
    [InlineData("page=-1&pageSize=-5")]
    [InlineData("page=2147483647&pageSize=2147483647")]
    public async Task AdminAudit_hostilePaging_doesNotReturn500(string query)
    {
        var adminId = await factory.CreateUserAsync("paging-audit-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var resp = await client.GetAsync($"/api/admin/audit?{query}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"hostile paging '{query}' must be clamped, not 500");
    }

    [Theory]
    [InlineData("pageIndex=46341&pageSize=46341")]
    [InlineData("pageIndex=2147483647&pageSize=2")]
    public async Task LogicalDevices_overflowPaging_doesNotReturn500(string query)
    {
        await factory.SeedHouseholdMemberAsync();

        var resp = await client.GetAsync($"/api/logical-devices?{query}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"overflow paging '{query}' must be clamped, not 500");
    }
}
