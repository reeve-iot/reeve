using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class MediaPlaneManagedApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public MediaPlaneManagedApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    private static void ManagedHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Managed:MediaPlane:WebRtc", "false");
        builder.UseSetting("Managed:MediaPlane:Transcoding", "true");
        builder.UseSetting("Managed:MediaPlane:ForceTranscode", "true");
    }

    [Fact]
    public async Task Managed_switches_are_reported_as_declared_and_listed_among_the_managed_features()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("media-plane-managed-get", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        using var host = factory.WithWebHostBuilder(ManagedHost);
        using var client = host.CreateClient();

        var status = await client.GetFromJsonAsync<MediaPlaneStatusResponse>("/api/admin/media-plane/status");
        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");

        (status!.Switches.WebRtc.Declared, status.Switches.Fmp4.Declared, status.Switches.Transcoding.Declared, status.Switches.ForceTranscode.Declared)
            .Should().Be((false, true, true, true));
        me.GetProperty("features").GetProperty("managedFeatures").EnumerateArray().Select(e => e.GetString()).Should().Contain("media-plane");
    }

    [Fact]
    public async Task Managed_switches_refuse_a_write_with_409_feature_managed()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("media-plane-managed-put", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        using var host = factory.WithWebHostBuilder(ManagedHost);
        using var client = host.CreateClient();

        var response = await client.PutAsJsonAsync("/api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(true, true, true));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("errorCode").GetString().Should().Be("feature_managed");
        body.GetProperty("feature").GetString().Should().Be("media-plane");
    }

    [Fact]
    public async Task Managed_switches_answer_a_user_without_the_manage_permission_with_403_not_409()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("media-plane-managed-guest", SeedIds.GuestRoleId);
        using var host = factory.WithWebHostBuilder(ManagedHost);
        using var client = host.CreateClient();

        var response = await client.PutAsJsonAsync("/api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(true, true, true));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
