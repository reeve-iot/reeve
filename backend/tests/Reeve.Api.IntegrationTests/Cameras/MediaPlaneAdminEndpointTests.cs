using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Cameras;

[Collection("IntegrationTests")]
public sealed class MediaPlaneAdminEndpointTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public MediaPlaneAdminEndpointTests(ReeveApiFactory factory)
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

    [Theory]
    [InlineData("api/admin/media-plane/status")]
    [InlineData("api/admin/media-plane/cameras")]
    [InlineData("api/admin/media-plane/hardware")]
    public async Task A_caller_without_the_view_claim_is_forbidden_before_the_service_runs(string route)
    {
        await factory.SeedPowerUserAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.CamerasMediaView);

        var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the class-level [Authorize(Policy = cameras.media.view)] denies the request at the pipeline");
    }

    [Theory]
    [InlineData("api/admin/media-plane/status")]
    [InlineData("api/admin/media-plane/cameras")]
    [InlineData("api/admin/media-plane/hardware")]
    public async Task The_same_caller_holding_the_claim_is_not_forbidden(string route)
    {
        await factory.SeedPowerUserAsync();

        var response = await client.GetAsync(route);

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "the withheld claim, not the seeded role, must be what the denial above turned on");
    }

    [Fact]
    public async Task A_caller_without_the_manage_claim_cannot_write_the_switches()
    {
        await factory.SeedPowerUserAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.CamerasMediaManage);

        var response = await client.PutAsJsonAsync(SwitchesRoute, AllOn);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the method-level [Authorize(Policy = cameras.media.manage)] denies the request at the pipeline");
    }

    [Fact]
    public async Task A_claim_the_database_no_longer_backs_is_stopped_by_the_service()
    {
        await factory.SeedPowerUserAsync();

        var response = await client.PutAsJsonAsync(SwitchesRoute, AllOn);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the attribute passed on the stale claim, so only the service's live read can deny this");
    }

    [Fact]
    public async Task A_caller_holding_both_grants_may_write_the_switches()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            "media-plane-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        var response = await client.PutAsJsonAsync(SwitchesRoute, AllOn);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private const string SwitchesRoute = "api/admin/media-plane/switches";

    private static UpdateMediaPlaneSwitchesRequest AllOn => new(true, true, true);
}
