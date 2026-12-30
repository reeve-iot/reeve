using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.Fixtures;
using Reeve.Contracts.Cameras;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.IntegrationTests.Cameras;

[Collection("IntegrationTests")]
public sealed class CameraMediaEndpointTests : IAsyncLifetime
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly List<Guid> registeredPlugins = [];
    private FakeCameraWorkload workload = null!;

    public CameraMediaEndpointTests(ReeveApiFactory factory)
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
        factory.Clock.Reset();
        await workload.DisposeAsync();
    }

    [Fact]
    public async Task Returns_the_transports_a_camera_offers()
    {
        var camera = await ArrangeCameraAsync();

        var info = await client.GetFromJsonAsync<CameraStreamInfoResponse>(StreamInfo(camera));

        info.Should().NotBeNull();
        info!.Snapshot.Should().Be($"/api/devices/{camera}/camera/snapshot");
        info.Mse.Should().Be($"/api/devices/{camera}/camera/stream.mp4");
        info.Socket.Should().Be($"/api/devices/{camera}/camera/stream.ws");
        info.MaxViewers.Should().Be(3);
    }

    [Fact]
    public async Task Omits_a_transport_the_camera_does_not_offer()
    {
        var camera = await ArrangeCameraAsync(new CameraMediaOrigin(
            workload.BaseUri, "/api/frame.jpeg", MseStreamPath: null));

        var info = await client.GetFromJsonAsync<CameraStreamInfoResponse>(StreamInfo(camera));

        info!.Snapshot.Should().NotBeNull();
        info.Mse.Should().BeNull();
        info.Socket.Should().BeNull("the socket carries the same stream, so it shares its absence");
    }

    [Fact]
    public async Task Returns_404_for_a_device_that_is_not_a_camera()
    {
        await ArrangeCameraAsync();
        var instanceId = await factory.CreatePluginInstanceAsync("fake-lights", "Lights");
        var light = await factory.CreateLogicalDeviceAsync("Light", "Kitchen", null, instanceId, "light-1");

        var response = await client.GetAsync(StreamInfo(light));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Returns_404_when_the_device_does_not_exist()
    {
        await ArrangeCameraAsync();

        var response = await client.GetAsync(StreamInfo(Guid.NewGuid()));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Returns_403_when_the_user_may_not_view_the_device()
    {
        var camera = await ArrangeCameraAsync();
        await HideFromCurrentUserAsync(camera);

        var response = await client.GetAsync(StreamInfo(camera));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Streams_a_snapshot_with_the_upstream_content_type()
    {
        var camera = await ArrangeCameraAsync();

        var response = await client.GetAsync($"api/devices/{camera}/camera/snapshot");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Streams_fmp4_without_buffering()
    {
        var camera = await ArrangeCameraAsync();
        using var viewer = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        using var response = await client.GetAsync(
            $"api/devices/{camera}/camera/stream.mp4", HttpCompletionOption.ResponseHeadersRead, viewer.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("video/mp4");

        await using var body = await response.Content.ReadAsStreamAsync(viewer.Token);
        var first = new byte[8];
        await body.ReadExactlyAsync(first, viewer.Token);

        Encoding.ASCII.GetString(first, 4, 4).Should().Be("ftyp", "an fMP4 stream starts with its brand");
        workload.OpenStreams.Should().Be(1);
        await viewer.CancelAsync();
    }

    [Fact]
    public async Task Does_not_offer_hls_at_all()
    {
        var camera = await ArrangeCameraAsync();
        var playlist = new Uri(client.BaseAddress!, $"api/devices/{camera}/camera/stream.m3u8");
        var segment = FakeCameraWorkload.Playlist.Split('\n')
            .Select(line => line.Trim())
            .First(line => line.Length > 0 && !line.StartsWith('#'));

        (await client.GetAsync(playlist)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync(new Uri(playlist, segment))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var info = await client.GetFromJsonAsync<CameraStreamInfoResponse>(StreamInfo(camera));
        info.Should().NotBeNull();
        typeof(CameraStreamInfoResponse).GetProperty("Hls")
            .Should().BeNull("an unusable transport must not be advertised at all");
    }

    [Fact]
    public async Task Returns_503_when_the_workload_is_unreachable()
    {
        var camera = await ArrangeCameraAsync(new CameraMediaOrigin(
            FakeCameraWorkload.DeadOrigin(), "/api/frame.jpeg", "/api/stream.mp4"));

        var response = await client.GetAsync($"api/devices/{camera}/camera/snapshot");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Returns_503_when_the_workload_answers_with_an_empty_picture()
    {
        var camera = await ArrangeCameraAsync(new CameraMediaOrigin(
            workload.BaseUri, "/api/empty.jpeg", "/api/stream.mp4"));

        var response = await client.GetAsync($"api/devices/{camera}/camera/snapshot");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task Gives_up_on_a_workload_that_accepts_the_connection_and_then_says_nothing()
    {
        var camera = await ArrangeCameraAsync(new CameraMediaOrigin(
            workload.BaseUri, "/api/mute.jpeg", "/api/stream.mp4"));
        var stopwatch = Stopwatch.StartNew();

        var response = await client.GetAsync($"api/devices/{camera}/camera/snapshot");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "a snapshot must not hang");
    }

    [Fact]
    public async Task Returns_503_when_the_plugin_instance_is_stopped()
    {
        var camera = await ArrangeCameraAsync(stopped: true);

        var response = await client.GetAsync(StreamInfo(camera));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    private const string Detection = "1755940123.456789-abc123";

    [Fact]
    public async Task Serves_the_snapshot_a_camera_kept_for_one_detection()
    {
        var camera = await ArrangeCameraAsync();

        var response = await client.GetAsync($"api/devices/{camera}/camera/events/{Detection}/snapshot.jpg");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(9, 9, 9);
        workload.RequestedPaths.Should().Contain($"/api/events/{Detection}/snapshot.jpg");
    }

    [Fact]
    public async Task Serves_the_clip_a_camera_kept_for_one_detection()
    {
        var camera = await ArrangeCameraAsync();

        var response = await client.GetAsync($"api/devices/{camera}/camera/events/{Detection}/clip.mp4");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("video/mp4");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(4, 4, 4);
        workload.RequestedPaths.Should().Contain($"/api/events/{Detection}/clip.mp4");
    }

    [Fact]
    public async Task Returns_404_for_a_camera_that_keeps_nothing_per_detection()
    {
        var camera = await ArrangeCameraAsync(new CameraMediaOrigin(
            workload.BaseUri, "/api/frame.jpeg", "/api/stream.mp4"));

        var response = await client.GetAsync($"api/devices/{camera}/camera/events/{Detection}/snapshot.jpg");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        workload.RequestedPaths.Should().BeEmpty("a camera with no event template has nothing to ask for");
    }

    [Theory]
    [InlineData("..%2f..%2fapi%2fconfig")]
    [InlineData("%2e%2e%2f%2e%2e%2fapi%2fconfig")]
    [InlineData("abc:1")]
    [InlineData("abc;1")]
    [InlineData("abc~1")]
    public async Task Refuses_an_event_id_outside_the_accepted_character_set(string crafted)
    {
        var camera = await ArrangeCameraAsync();

        var response = await client.GetAsync($"api/devices/{camera}/camera/events/{crafted}/snapshot.jpg");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        workload.RequestedPaths.Should().BeEmpty(
            "a crafted event id must not reach any endpoint on the workload, refused or otherwise");
    }

    [Fact]
    public async Task Refuses_a_malformed_event_id_without_revealing_whether_the_device_exists()
    {
        await ArrangeCameraAsync();

        var response = await client.GetAsync(
            $"api/devices/{Guid.NewGuid()}/camera/events/abc;1/snapshot.jpg");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void The_clip_deadline_is_not_the_snapshot_deadline()
    {
        var options = factory.Services
            .GetRequiredService<IOptions<CameraMediaOptions>>().Value;

        options.EventClipTimeout.Should().BeGreaterThan(options.SnapshotTimeout);
    }

    [Fact]
    public async Task Refuses_event_media_past_its_own_budget_without_touching_the_viewer_one()
    {
        var budget = factory.Services.GetRequiredService<IOptions<CameraMediaOptions>>().Value.MaxEventMedia;
        var camera = await ArrangeCameraAsync(new CameraMediaOrigin(
            workload.BaseUri, "/api/frame.jpeg", "/api/stream.mp4")
        {
            EventSnapshotPathTemplate = "/api/events/{eventId}/snapshot.jpg",
            EventClipPathTemplate = "/api/events/{eventId}/mute.mp4",
        });
        using var holding = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var held = Enumerable.Range(0, budget)
            .Select(i => client.GetAsync($"api/devices/{camera}/camera/events/held{i}/clip.mp4", holding.Token))
            .ToList();

        while (workload.RequestedPaths.Count(path => path.Contains("mute.mp4", StringComparison.Ordinal)) < budget)
        {
            await Task.Delay(50, holding.Token);
        }

        var refused = await client.GetAsync($"api/devices/{camera}/camera/events/{Detection}/snapshot.jpg");
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
            "the event budget is spent, and a snapshot spends the same one a clip does");

        using var viewer = await OpenStreamAsync(camera, holding.Token);
        viewer.StatusCode.Should().Be(HttpStatusCode.OK,
            "the viewer budget is a different budget and event media never spends it");

        await holding.CancelAsync();
        held.ForEach(task => task.ContinueWith(_ => { }, TaskScheduler.Default));
    }

    [Fact]
    public async Task Event_media_takes_no_viewer_slot()
    {
        var camera = await ArrangeCameraAsync();
        using var viewers = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var held = new List<HttpResponseMessage>();

        for (var i = 0; i < 3; i++)
        {
            held.Add(await OpenStreamAsync(camera, viewers.Token));
        }

        var response = await client.GetAsync($"api/devices/{camera}/camera/events/{Detection}/snapshot.jpg");

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the camera is full of live viewers, and this is not one");
        held.ForEach(r => r.Dispose());
        await viewers.CancelAsync();
    }

    [Fact]
    public async Task Refuses_a_bearer_token_on_the_event_media_route()
    {
        var camera = await ArrangeCameraAsync();
        using var bearer = factory.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.fakepayload.fakesignature");

        var response = await bearer.GetAsync($"api/devices/{camera}/camera/events/{Detection}/snapshot.jpg");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).ToLowerInvariant()
            .Should().Contain("interactive authentication required");
    }

    [Fact]
    public async Task Accepts_a_session_cookie()
    {
        var camera = await ArrangeCameraAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/devices/{camera}/camera/snapshot");
        var response = await client.SendAsync(request);

        request.Headers.Authorization.Should().BeNull();
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Refuses_a_bearer_token_on_media_routes()
    {
        var camera = await ArrangeCameraAsync();
        using var bearer = factory.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.fakepayload.fakesignature");

        var response = await bearer.GetAsync(StreamInfo(camera));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).ToLowerInvariant()
            .Should().Contain("interactive authentication required");
    }

    [Fact]
    public async Task Returns_429_once_the_camera_has_its_full_complement_of_viewers()
    {
        var camera = await ArrangeCameraAsync();
        using var viewers = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var held = new List<HttpResponseMessage>();

        for (var i = 0; i < 3; i++)
        {
            held.Add(await OpenStreamAsync(camera, viewers.Token));
        }

        var refused = await client.GetAsync(
            $"api/devices/{camera}/camera/stream.mp4", HttpCompletionOption.ResponseHeadersRead, viewers.Token);

        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        held.ForEach(response => response.Dispose());
        await viewers.CancelAsync();
    }

    private async Task<HttpResponseMessage> OpenOnceAdmittedAsync(Guid camera, CancellationToken cancellationToken)
    {
        while (true)
        {
            var response = await client.GetAsync(
                $"api/devices/{camera}/camera/stream.mp4", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(20, cancellationToken);
        }
    }

    [Fact]
    public async Task Frees_the_slot_when_the_viewer_disconnects()
    {
        var camera = await ArrangeCameraAsync();
        using var staying = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var leaving = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var first = await OpenStreamAsync(camera, staying.Token);
        var second = await OpenStreamAsync(camera, staying.Token);
        var abandoned = await OpenStreamAsync(camera, leaving.Token);
        (await client.GetAsync($"api/devices/{camera}/camera/stream.mp4",
                HttpCompletionOption.ResponseHeadersRead, staying.Token))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the camera is full");

        await leaving.CancelAsync();
        abandoned.Dispose();

        var admitted = await OpenOnceAdmittedAsync(camera, staying.Token);

        admitted.StatusCode.Should().Be(HttpStatusCode.OK);
        admitted.Dispose();
        first.Dispose();
        second.Dispose();
        await staying.CancelAsync();
    }

    [Fact]
    public async Task Answers_a_probe_without_dialling_the_workload()
    {
        var camera = await ArrangeCameraAsync();

        using var request = new HttpRequestMessage(HttpMethod.Head, MseStream(camera));
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        workload.Requests.Should().Be(0, "the slot budget answers this, not the camera");
    }

    [Fact]
    public async Task Marks_a_probe_no_store()
    {
        var camera = await ArrangeCameraAsync();

        using var request = new HttpRequestMessage(HttpMethod.Head, MseStream(camera));
        var response = await client.SendAsync(request);

        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.Pragma.ToString().Should().Contain("no-cache");
    }

    [Fact]
    public async Task Refuses_a_probe_once_the_camera_has_its_full_complement_of_viewers()
    {
        var camera = await ArrangeCameraAsync();
        using var viewers = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var held = new List<HttpResponseMessage>();
        for (var i = 0; i < 3; i++)
        {
            held.Add(await OpenStreamAsync(camera, viewers.Token));
        }

        var dialled = workload.Requests;
        using var request = new HttpRequestMessage(HttpMethod.Head, MseStream(camera));
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        response.Headers.CacheControl!.NoStore.Should().BeTrue("a stored limit verdict outlives the limit");
        workload.Requests.Should().Be(dialled, "a refusal needs the camera even less than an answer does");
        held.ForEach(response => response.Dispose());
        await viewers.CancelAsync();
    }

    [Fact]
    public async Task Gives_the_probe_slot_straight_back()
    {
        var camera = await ArrangeCameraAsync();
        using var viewers = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var first = await OpenStreamAsync(camera, viewers.Token);
        var second = await OpenStreamAsync(camera, viewers.Token);

        for (var i = 0; i < 5; i++)
        {
            using var probe = new HttpRequestMessage(HttpMethod.Head, MseStream(camera));
            (await client.SendAsync(probe)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var admitted = await client.GetAsync(
            MseStream(camera), HttpCompletionOption.ResponseHeadersRead, viewers.Token);

        admitted.StatusCode.Should().Be(HttpStatusCode.OK, "the camera still has its third slot");
        admitted.Dispose();
        first.Dispose();
        second.Dispose();
        await viewers.CancelAsync();
    }

    [Fact]
    public async Task Returns_404_for_a_probe_of_a_stream_the_camera_does_not_offer()
    {
        var camera = await ArrangeCameraAsync(new CameraMediaOrigin(
            workload.BaseUri, "/api/frame.jpeg", MseStreamPath: null));

        using var request = new HttpRequestMessage(HttpMethod.Head, MseStream(camera));
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Returns_403_for_a_probe_the_user_may_not_make()
    {
        var camera = await ArrangeCameraAsync();
        await HideFromCurrentUserAsync(camera);

        using var request = new HttpRequestMessage(HttpMethod.Head, MseStream(camera));
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Refuses_a_bearer_token_on_a_probe()
    {
        var camera = await ArrangeCameraAsync();
        using var bearer = factory.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.fakepayload.fakesignature");

        using var request = new HttpRequestMessage(HttpMethod.Head, MseStream(camera));
        var response = await bearer.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Does_not_route_a_probe_to_an_action_that_only_declares_get()
    {
        var camera = await ArrangeCameraAsync();

        using var request = new HttpRequestMessage(HttpMethod.Head, StreamInfo(camera));
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Names_the_codec_the_samples_carry_not_the_one_the_workload_advertises()
    {
        var camera = await ArrangeCameraAsync();
        using var viewer = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        using var socket = await OpenSocketAsync(camera, viewer.Token);
        var handshake = await ReadHandshakeAsync(socket, viewer.Token);

        handshake.MimeTypes[0].Should().Be("video/mp4; codecs=\"avc1.4d0032,mp4a.40.2\"");
        handshake.DescribesRealMedia.Should().BeTrue();
        handshake.MimeTypes.Should().Contain(FakeCameraWorkload.AdvertisedContentType,
            "a disagreeing source is still worth offering as a fallback");
    }

    [Fact]
    public async Task Names_the_handshake_fields_exactly_as_the_client_reads_them()
    {
        var camera = await ArrangeCameraAsync();
        using var viewer = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        using var socket = await OpenSocketAsync(camera, viewer.Token);
        var raw = await ReadHandshakeTextAsync(socket, viewer.Token);

        raw.Should().Contain("\"mimeTypes\"").And.NotContain("\"MimeTypes\"");
        raw.Should().Contain("\"type\"").And.NotContain("\"Type\"");
        raw.Should().Contain("\"describesRealMedia\"").And.NotContain("\"DescribesRealMedia\"");
    }

    [Fact]
    public async Task Sends_a_corrected_init_segment_before_any_media()
    {
        var camera = await ArrangeCameraAsync();
        using var viewer = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        using var socket = await OpenSocketAsync(camera, viewer.Token);
        await ReadHandshakeAsync(socket, viewer.Token);
        var initSegment = await ReadBinaryAsync(socket, viewer.Token);

        Encoding.ASCII.GetString(initSegment, 4, 4).Should().Be("ftyp");
        var hex = Convert.ToHexString(initSegment);
        hex.Should().Contain("674D0032", "the parameter sets the samples carry belong in the container");
        hex.Should().NotContain("6742000AF841A2", "the placeholder describes a picture that does not exist");
    }

    [Fact]
    public async Task Refuses_a_plain_request_to_the_socket_route()
    {
        var camera = await ArrangeCameraAsync();

        var response = await client.GetAsync($"api/devices/{camera}/camera/stream.ws");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Counts_a_socket_against_the_same_viewer_budget()
    {
        var camera = await ArrangeCameraAsync();
        using var viewers = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var held = new List<HttpResponseMessage>();
        for (var i = 0; i < 3; i++)
        {
            held.Add(await OpenStreamAsync(camera, viewers.Token));
        }

        var refused = async () => await OpenSocketAsync(camera, viewers.Token);

        (await refused.Should().ThrowAsync<Exception>()).Which.Message
            .Should().Contain("429", "the camera is already full");
        held.ForEach(response => response.Dispose());
        await viewers.CancelAsync();
    }

    [Fact]
    public async Task Frees_the_slot_when_the_socket_closes()
    {
        var camera = await ArrangeCameraAsync();
        using var viewers = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var socket = await OpenSocketAsync(camera, viewers.Token);
        await ReadHandshakeAsync(socket, viewers.Token);
        await WaitUntilAsync(() => workload.OpenStreams == 1, TimeSpan.FromSeconds(20));

        socket.Dispose();
        await WaitUntilAsync(() => workload.OpenStreams == 0, TimeSpan.FromSeconds(20));

        var readmitted = await OpenStreamAsync(camera, viewers.Token);
        readmitted.Dispose();
        await viewers.CancelAsync();
    }

    [Fact]
    public async Task Gives_up_on_a_stream_that_never_describes_itself()
    {
        var camera = await ArrangeCameraAsync(new CameraMediaOrigin(
            workload.BaseUri, "/api/frame.jpeg", "/api/notmp4.mp4"));
        var stopwatch = Stopwatch.StartNew();

        var refused = async () => await OpenSocketAsync(camera, CancellationToken.None);

        (await refused.Should().ThrowAsync<Exception>()).Which.Message
            .Should().Contain("503", "an unplayable stream is the camera being unavailable");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), "the deadline must fire");
        await WaitUntilAsync(() => workload.OpenStreams == 0, TimeSpan.FromSeconds(20));
    }

    private static string StreamInfo(Guid deviceId) => $"api/devices/{deviceId}/camera/stream-info";

    private static string MseStream(Guid deviceId) => $"api/devices/{deviceId}/camera/stream.mp4";

    private async Task<Guid> ArrangeCameraAsync(CameraMediaOrigin? origin = null, bool stopped = false)
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"camera-viewer-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        Guid instanceId;
        if (stopped)
        {
            instanceId = await factory.CreateStoppedPluginInstanceAsync("fake-camera", "Fake Camera");
        }
        else
        {
            var plugin = new FakeCameraPlugin
            {
                Origin = origin ?? new CameraMediaOrigin(
                    workload.BaseUri, "/api/frame.jpeg", "/api/stream.mp4")
                {
                    EventSnapshotPathTemplate = "/api/events/{eventId}/snapshot.jpg",
                    EventClipPathTemplate = "/api/events/{eventId}/clip.mp4",
                },
            };
            instanceId = await factory.CreateRunningPluginInstanceAsync("fake-camera", "Fake Camera", plugin);
            registeredPlugins.Add(instanceId);
        }

        var deviceId = await factory.CreateLogicalDeviceAsync("Camera", "Front Door", null, instanceId, "camera-1");

        return deviceId;
    }

    private async Task HideFromCurrentUserAsync(Guid deviceId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(
            TestAuthHandler.UserId, deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();
    }

    private async Task<HttpResponseMessage> OpenStreamAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var response = await client.GetAsync(
            $"api/devices/{deviceId}/camera/stream.mp4", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        await body.ReadExactlyAsync(new byte[8], cancellationToken);
        return response;
    }

    private async Task<WebSocket> OpenSocketAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var wsClient = factory.Server.CreateWebSocketClient();
        return await wsClient.ConnectAsync(
            new Uri(factory.Server.BaseAddress, $"api/devices/{deviceId}/camera/stream.ws"),
            cancellationToken);
    }

    private static async Task<CameraSocketHandshakeDto> ReadHandshakeAsync(
        WebSocket socket, CancellationToken cancellationToken)
    {
        return JsonSerializer.Deserialize<CameraSocketHandshakeDto>(
            await ReadHandshakeTextAsync(socket, cancellationToken),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = false })!;
    }

    private static async Task<string> ReadHandshakeTextAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8 * 1024];
        var received = await socket.ReceiveAsync(buffer, cancellationToken);
        received.MessageType.Should().Be(WebSocketMessageType.Text, "the first frame configures the client");
        return Encoding.UTF8.GetString(buffer, 0, received.Count);
    }

    private static async Task<byte[]> ReadBinaryAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[256 * 1024];
        var received = await socket.ReceiveAsync(buffer, cancellationToken);
        received.MessageType.Should().Be(WebSocketMessageType.Binary);
        return buffer[..received.Count];
    }

    private sealed record CameraSocketHandshakeDto(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("mimeTypes")] IReadOnlyList<string> MimeTypes,
        [property: JsonPropertyName("describesRealMedia")] bool DescribesRealMedia);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline && !condition())
        {
            await Task.Delay(50);
        }

        condition().Should().BeTrue("the condition should have become true within {0}", timeout);
    }
}
