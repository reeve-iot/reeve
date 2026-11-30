using System.Net;
using System.Text;
using AwesomeAssertions;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class SkipEndpointAuthorizationTests(ReeveApiFactory factory) : IDisposable
{
    private const string Route = "/api/admin/cluster/skips";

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

        using var response = await PostAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_household_member_without_home_manage_gets_403()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("skip-member", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        using var response = await PostAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_caller_with_home_manage_reaches_the_library()
    {
        await factory.ResetDatabaseAsync();

        using var response = await PostAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<HttpResponseMessage> PostAsync()
    {
        using var client = factory.CreateClient();
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");
        return await client.PostAsync(Route, body);
    }
}
