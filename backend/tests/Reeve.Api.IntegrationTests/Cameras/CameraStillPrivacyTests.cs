using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.Fixtures;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.IntegrationTests.Cameras;

[Collection("IntegrationTests")]
public sealed class CameraStillPrivacyTests : IAsyncLifetime
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly List<Guid> registeredPlugins = [];
    private FakeCameraWorkload workload = null!;

    public CameraStillPrivacyTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public async ValueTask InitializeAsync() => workload = await FakeCameraWorkload.StartAsync();

    public async ValueTask DisposeAsync()
    {
        foreach (var instanceId in registeredPlugins)
        {
            factory.UnregisterOnboardingProviderForTests(instanceId);
        }

        TestAuthHandler.UserId = defaultUserId;
        await workload.DisposeAsync();
    }

    [Theory]
    [InlineData(true, false, "PrivacyShutterClosed")]
    [InlineData(false, true, "LivestreamPrivacyOn")]
    [InlineData(true, true, "PrivacyShutterClosed")]
    public async Task Refuses_the_still_while_privacy_is_on_without_dialling_the_camera(
        bool shutterClosed, bool livestreamPrivate, string expectedCode)
    {
        var camera = await ArrangeCameraAsync(shutterClosed, livestreamPrivate);

        var response = await client.GetAsync(Snapshot(camera));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be(expectedCode);
        workload.Requests.Should().Be(0, "a withheld still must not even be fetched");
    }

    [Fact]
    public async Task Serves_the_still_while_privacy_is_off()
    {
        var camera = await ArrangeCameraAsync(shutterClosed: false, livestreamPrivate: false);

        var response = await client.GetAsync(Snapshot(camera));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Serves_the_still_for_a_camera_that_declares_no_privacy()
    {
        var camera = await ArrangeCameraAsync(shutterClosed: null, livestreamPrivate: null);

        var response = await client.GetAsync(Snapshot(camera));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(1, 2, 3);
    }

    private static string Snapshot(Guid deviceId) => $"api/devices/{deviceId}/camera/snapshot";

    private async Task<Guid> ArrangeCameraAsync(bool? shutterClosed, bool? livestreamPrivate)
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"camera-viewer-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var instanceId = await factory.CreateRunningPluginInstanceAsync(
            "fake-camera",
            "Fake Camera",
            new FakeCameraPlugin { Origin = new CameraMediaOrigin(workload.BaseUri, "/api/frame.jpeg", "/api/stream.mp4") });
        registeredPlugins.Add(instanceId);
        var deviceId = Guid.NewGuid();
        await factory.CreateTypedDeviceAsync(
            deviceId, "Camera", "{}", "{}", instanceId,
            new CameraDevice(
                deviceId, $"source-{deviceId}", "Front Door", Online: true, LastUpdateUtc: null,
                PrivacyShutter: shutterClosed, LivestreamPrivacy: livestreamPrivate));

        return deviceId;
    }
}
