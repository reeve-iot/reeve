using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class ClusterStatusEndpointTests(ReeveApiFactory factory) : IDisposable
{
    private const string Route = "/api/admin/cluster/status";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    [Fact]
    public async Task An_unauthenticated_caller_gets_401()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = Guid.Empty;

        using var client = factory.CreateClient();
        using var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_household_member_without_home_manage_gets_403()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("status-member", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        using var client = factory.CreateClient();
        using var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_caller_with_home_manage_reads_the_members()
    {
        await factory.ResetDatabaseAsync();

        using var client = factory.CreateClient();
        using var response = await client.GetAsync(Route);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("members").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_fenced_replica_still_serves_a_home_manage_caller_and_refuses_the_rest()
    {
        await factory.ResetDatabaseAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory);
        await replica.FenceAsync();

        using var allowed = await replica.Client.GetAsync(Route);
        TestAuthHandler.UserId = Guid.Empty;
        using var anonymous = await replica.Client.GetAsync(Route);

        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
