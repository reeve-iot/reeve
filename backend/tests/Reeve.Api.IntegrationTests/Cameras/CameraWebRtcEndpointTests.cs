using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.Fixtures;
using Reeve.Contracts.Cameras;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.IntegrationTests.Cameras;

[Collection("IntegrationTests")]
public sealed class CameraWebRtcEndpointTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly List<Guid> registeredPlugins = [];

    public CameraWebRtcEndpointTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (var instanceId in registeredPlugins)
        {
            factory.UnregisterOnboardingProviderForTests(instanceId);
        }

        TestAuthHandler.UserId = defaultUserId;
        client.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Advertises_the_signalling_socket_for_a_camera_that_negotiates()
    {
        var (deviceId, _) = await ArrangeAsync();

        var info = await client.GetFromJsonAsync<CameraStreamInfoResponse>(
            $"api/devices/{deviceId}/camera/stream-info");

        info!.WebRtc.Should().Be($"/api/devices/{deviceId}/camera/webrtc.ws");
        info.Mse.Should().BeNull();
        info.Snapshot.Should().BeNull();
    }

    [Fact]
    public async Task Refuses_to_negotiate_with_a_camera_whose_plugin_does_not()
    {
        var deviceId = await ArrangePlainCameraAsync();

        var response = await client.GetAsync($"api/devices/{deviceId}/camera/webrtc.ws");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Answers_a_status_when_the_camera_will_not_open_a_session()
    {
        var (deviceId, plugin) = await ArrangeAsync();
        plugin.Negotiates = false;
        using var cancellation = new CancellationTokenSource(Patience);

        var connecting = async () => await ConnectAsync(deviceId, cancellation.Token);

        (await connecting.Should().ThrowAsync<Exception>()).And.Message.Should().Contain("503");
    }

    [Fact]
    public async Task Refuses_a_request_that_is_not_a_socket()
    {
        var (deviceId, _) = await ArrangeAsync();

        var response = await client.GetAsync($"api/devices/{deviceId}/camera/webrtc.ws");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Announces_no_ice_servers_before_anything_else()
    {
        var (deviceId, _) = await ArrangeAsync();
        using var cancellation = new CancellationTokenSource(Patience);
        using var socket = await ConnectAsync(deviceId, cancellation.Token);

        var announced = JsonDocument.Parse(await ReadTextAsync(socket, cancellation.Token)).RootElement;

        announced.GetProperty("type").GetString().Should().Be("ice-servers");
        announced.GetProperty("iceTransportPolicy").GetString().Should().Be("all");
        announced.GetProperty("iceServers").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Carries_the_viewers_offer_to_the_camera()
    {
        var (deviceId, plugin) = await ArrangeAsync();
        using var cancellation = new CancellationTokenSource(Patience);
        using var socket = await ConnectAsync(deviceId, cancellation.Token);
        await ReadTextAsync(socket, cancellation.Token);

        await SendAsync(socket, """{"type":"offer","sdp":"v=0 from the viewer"}""", cancellation.Token);

        await WaitUntilAsync(() => plugin.Session?.Received.Count > 0);
        var offer = plugin.Session!.Received.Single();
        offer.Kind.Should().Be(CameraSignalKind.Offer);
        offer.Sdp.Should().Be("v=0 from the viewer");
    }

    [Fact]
    public async Task Carries_the_cameras_answer_to_the_viewer()
    {
        var (deviceId, plugin) = await ArrangeAsync();
        using var cancellation = new CancellationTokenSource(Patience);
        using var socket = await ConnectAsync(deviceId, cancellation.Token);
        await ReadTextAsync(socket, cancellation.Token);
        await WaitUntilAsync(() => plugin.Session is not null);

        await plugin.Session!.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Sdp: "v=0 from the camera"));

        var answer = JsonDocument.Parse(await ReadTextAsync(socket, cancellation.Token)).RootElement;
        answer.GetProperty("type").GetString().Should().Be("answer");
        answer.GetProperty("sdp").GetString().Should().Be("v=0 from the camera");
    }

    [Fact]
    public async Task Ends_the_session_on_the_camera_when_the_viewer_leaves()
    {
        var (deviceId, plugin) = await ArrangeAsync();
        using var cancellation = new CancellationTokenSource(Patience);
        var socket = await ConnectAsync(deviceId, cancellation.Token);
        await ReadTextAsync(socket, cancellation.Token);
        await WaitUntilAsync(() => plugin.Session is not null);

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cancellation.Token);

        await WaitUntilAsync(() => plugin.Session!.Disposed);
        socket.Dispose();
    }

    private async Task<Guid> ArrangePlainCameraAsync()
    {
        var (deviceId, _) = await ArrangeDeviceAsync("fake-camera", "Fake Camera", new FakeCameraPlugin());
        return deviceId;
    }

    private async Task<(Guid DeviceId, FakeWebRtcCameraPlugin Plugin)> ArrangeAsync()
    {
        var plugin = new FakeWebRtcCameraPlugin();
        var (deviceId, _) = await ArrangeDeviceAsync("fake-webrtc-camera", "Fake WebRTC Camera", plugin);

        return (deviceId, plugin);
    }

    private async Task<(Guid DeviceId, Guid InstanceId)> ArrangeDeviceAsync(string pluginId, string name, IReevePlugin plugin)
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"camera-viewer-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var instanceId = await factory.CreateRunningPluginInstanceAsync(pluginId, name, plugin);
        registeredPlugins.Add(instanceId);
        return (
            await factory.CreateLogicalDeviceAsync("Camera", "Front Door", null, instanceId, "camera-1"),
            instanceId);
    }

    [Fact]
    public async Task Answers_a_plane_pulled_camera_from_the_media_plane()
    {
        var (deviceId, instanceId) = await ArrangePlanePulledCameraAsync();
        using var cancellation = new CancellationTokenSource(Patience);
        using var socket = await ConnectAsync(deviceId, cancellation.Token);
        await ReadTextAsync(socket, cancellation.Token);

        await SendAsync(socket, """{"type":"offer","sdp":"v=0 offered to the plane"}""", cancellation.Token);

        var answer = JsonDocument.Parse(await ReadTextAsync(socket, cancellation.Token)).RootElement;
        answer.GetProperty("type").GetString().Should().Be("answer");
        answer.GetProperty("sdp").GetString().Should().Be(FakeMediaPlane.Answer);
        answer.GetProperty("via").GetString().Should().Be(CameraAnswerVia.MediaPlane);
        var served = factory.MediaPlane.Offers.Should()
            .ContainSingle(offer => offer.Sdp == "v=0 offered to the plane").Subject;
        factory.MediaPlane.Registered.Should().Contain(served.Path);
        served.Path.Should().StartWith($"reeve-{instanceId:N}-");
    }

    [Fact]
    public async Task Announces_the_hosts_ice_servers_for_a_plane_pulled_camera_too()
    {
        var (deviceId, instanceId) = await ArrangePlanePulledCameraAsync();
        using var cancellation = new CancellationTokenSource(Patience);
        using var socket = await ConnectAsync(deviceId, cancellation.Token);

        var announced = JsonDocument.Parse(await ReadTextAsync(socket, cancellation.Token)).RootElement;

        announced.GetProperty("type").GetString().Should().Be("ice-servers");
        factory.MediaPlane.Offers.Should()
            .NotContain(offer => offer.Path.StartsWith($"reeve-{instanceId:N}-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ends_the_planes_session_when_the_viewer_leaves()
    {
        var (deviceId, instanceId) = await ArrangePlanePulledCameraAsync();
        using var cancellation = new CancellationTokenSource(Patience);
        var socket = await ConnectAsync(deviceId, cancellation.Token);
        await ReadTextAsync(socket, cancellation.Token);
        await SendAsync(socket, """{"type":"offer","sdp":"v=0 from a viewer that leaves"}""", cancellation.Token);
        await ReadTextAsync(socket, cancellation.Token);

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cancellation.Token);

        await WaitUntilAsync(() => factory.MediaPlane.Deleted
            .Any(resource => resource.StartsWith($"reeve-{instanceId:N}-", StringComparison.Ordinal)));
        socket.Dispose();
    }

    [Fact]
    public async Task Serves_a_second_viewer_of_the_same_camera()
    {
        var (deviceId, _) = await ArrangePlanePulledCameraAsync();
        using var cancellation = new CancellationTokenSource(Patience);
        using var first = await ConnectAsync(deviceId, cancellation.Token);
        await ReadTextAsync(first, cancellation.Token);
        await SendAsync(first, """{"type":"offer","sdp":"v=0 from the first viewer"}""", cancellation.Token);
        await ReadTextAsync(first, cancellation.Token);

        using var second = await ConnectAsync(deviceId, cancellation.Token);
        await ReadTextAsync(second, cancellation.Token);
        await SendAsync(second, """{"type":"offer","sdp":"v=0 from the second viewer"}""", cancellation.Token);

        var answer = JsonDocument.Parse(await ReadTextAsync(second, cancellation.Token)).RootElement;
        answer.GetProperty("type").GetString().Should().Be("answer");
        answer.GetProperty("sdp").GetString().Should().Be(FakeMediaPlane.Answer);
    }

    [Fact]
    public async Task Refuses_to_negotiate_when_the_plugin_declares_no_origin()
    {
        var (deviceId, _) = await ArrangePlanePulledCameraAsync(origin: null);

        var response = await client.GetAsync($"api/devices/{deviceId}/camera/webrtc.ws");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task<(Guid DeviceId, Guid InstanceId)> ArrangePlanePulledCameraAsync(
        string? origin = "rtsp://camera.invalid:554/front-door")
    {
        var (deviceId, instanceId) = await ArrangeDeviceAsync(
            "fake-plane-camera",
            "Fake Plane Camera",
            new FakePlanePulledCameraPlugin { Origin = origin is null ? null : new Uri(origin) });
        return (deviceId, instanceId);
    }

    private async Task<WebSocket> ConnectAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var wsClient = factory.Server.CreateWebSocketClient();
        return await wsClient.ConnectAsync(
            new Uri(factory.Server.BaseAddress, $"api/devices/{deviceId}/camera/webrtc.ws"),
            cancellationToken);
    }

    private static async Task<string> ReadTextAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var received = await socket.ReceiveAsync(buffer, cancellationToken);
        received.MessageType.Should().Be(WebSocketMessageType.Text, "signalling is text and never bytes");
        return Encoding.UTF8.GetString(buffer, 0, received.Count);
    }

    private static Task SendAsync(WebSocket socket, string message, CancellationToken cancellationToken) =>
        socket.SendAsync(
            Encoding.UTF8.GetBytes(message).AsMemory(), WebSocketMessageType.Text, true, cancellationToken)
            .AsTask();

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }

        condition().Should().BeTrue("the relay should have got there within {0}", Patience);
    }
}
