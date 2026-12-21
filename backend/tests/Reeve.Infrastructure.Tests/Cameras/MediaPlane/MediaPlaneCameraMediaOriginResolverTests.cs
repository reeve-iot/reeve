using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneCameraMediaOriginResolverTests
{
    private static readonly Guid Instance = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private const string Camera = "cam-1";

    public interface IPlanePlugin : IReevePlugin, ICameraPlaneIngestSource;

    private sealed record Call(HttpMethod Method, string Uri, string Body);

    private sealed class Cluster : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];
        public bool PlaneTakesRegistrations { get; set; } = true;
        public bool RemuxTakesStreams { get; set; } = true;

        public string? HeldByAnotherReplica { get; set; }

        public bool HeldOpenByAnotherReplica { get; set; }

        public Dictionary<string, string> Publishing { get; } = [];

        public int NotReadyReads { get; set; }

        public bool? PlaneWasCarryingWhenRemuxWasTold { get; private set; }

        private bool carrying;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(new Call(request.Method, $"{uri.Scheme}://{uri.Authority}{uri.PathAndQuery}", body));

            var isRemux = uri.Port == 1984;
            if (!isRemux && uri.AbsolutePath.Contains("/paths/get/", StringComparison.Ordinal)
                && !uri.AbsolutePath.Contains("/config/", StringComparison.Ordinal))
            {
                var name = uri.AbsolutePath.Split('/').Last();
                var ready = NotReadyReads-- <= 0;
                carrying |= ready;
                var tracks = Publishing.TryGetValue(name, out var codec)
                    ? "[{\"codec\":\"" + codec + "\",\"codecProps\":{\"width\":1280}}]"
                    : "[]";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ready\":" + (ready ? "true" : "false") + ",\"tracks2\":" + tracks + "}"),
                };
            }

            if (!isRemux && uri.AbsolutePath.Contains("/paths/get/", StringComparison.Ordinal))
            {
                return HeldByAnotherReplica is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"source\":\"" + HeldByAnotherReplica + "\""
                            + (HeldOpenByAnotherReplica ? ",\"sourceOnDemand\":false" : string.Empty) + "}"),
                    };
            }

            if (isRemux && request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}"),
                };
            }

            if (isRemux && request.Method == HttpMethod.Put)
            {
                PlaneWasCarryingWhenRemuxWasTold ??= carrying;
            }

            var accepted = isRemux ? RemuxTakesStreams : PlaneTakesRegistrations;
            return new HttpResponseMessage(accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        }
    }

    private static IPluginInstanceManager Holding(IReevePlugin? plugin)
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(Instance).Returns(plugin);
        return manager;
    }

    private static IPlanePlugin APlaneBackedCamera()
    {
        var plugin = Substitute.For<IPlanePlugin>();
        plugin.GetPlaneIngestAsync(Camera, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(CameraPlaneIngest.HostNegotiated));
        return plugin;
    }

    private static IPlanePlugin ACameraThePlaneCanDial()
    {
        var plugin = Substitute.For<IPlanePlugin>();
        plugin.GetPlaneIngestAsync(Camera, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(
                CameraPlaneIngest.Pull(new Uri("rtsp://192.0.2.10:554/stream"), "viewer", "a-camera-password")));
        return plugin;
    }

    private static IPlanePlugin ACameraThisReplicaDoesNotHold()
    {
        var plugin = Substitute.For<IPlanePlugin>();
        plugin.GetPlaneIngestAsync(Camera, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(null));
        return plugin;
    }

    private static IPlanePlugin ACameraWhoseDeclarationThrows()
    {
        var plugin = Substitute.For<IPlanePlugin>();
        plugin.GetPlaneIngestAsync(Camera, Arg.Any<CancellationToken>())
            .Returns<ValueTask<CameraPlaneIngest?>>(_ => throw new InvalidOperationException("the plugin is wedged"));
        return plugin;
    }

    private static ICameraMediaOriginResolver AnInnerResolver(CameraMediaOrigin? origin = null)
    {
        var inner = Substitute.For<ICameraMediaOriginResolver>();
        inner.ResolveAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(origin));
        return inner;
    }

    private static Task<CameraMediaOrigin?> Resolve(
        Cluster cluster,
        IReevePlugin? plugin,
        ICameraMediaOriginResolver inner,
        bool remuxDeployed = true,
        bool planeEnabled = true,
        Uri? rtsp = null,
        Uri? remux = null,
        string? encoderHardware = null,
        MediaPlaneCameraCodecs? codecs = null,
        MediaPlaneEffectiveSwitches? switches = null,
        MediaPlaneSettings? switchesSee = null,
        StepClock? clock = null)
    {
        var options = FixedMediaPlaneSettings.Of(new MediaPlaneSettings
        {
            ControlAddress = planeEnabled ? new Uri("http://plane.invalid:9997/") : null,
            SignallingAddress = planeEnabled ? new Uri("http://plane.invalid:8889/") : null,
            Username = planeEnabled ? "reeve" : null,
            Password = planeEnabled ? "plane-password" : null,
            IngestAddress = new Uri("http://198.51.100.4:8080/"),
            IngestSecret = "an-ingest-secret-no-installation-shares",
            RemuxAddress = remuxDeployed ? remux ?? new Uri("http://remux.invalid:1984/") : null,
            EncoderHardware = encoderHardware,
            RtspAddress = remuxDeployed ? rtsp ?? new Uri("rtsp://plane.invalid:8554/") : null,
        });

        var client = new HttpClient(cluster);
        var paths = new MediaPlaneCameraPaths(
            Holding(plugin),
            new MediaMtxControlClient(client, options, new MediaPlaneAddRefusals(TimeProvider.System), new MediaPlaneUnreadyPaths(clock ?? TimeProvider.System), new MediaPlaneRegisteredCredentials(), NullLogger<MediaMtxControlClient>.Instance),
            options,
            MediaPlaneCameraPathsTests.NoPeers(),
            NullLogger<MediaPlaneCameraPaths>.Instance);

        var asked = switches ?? new MediaPlaneEffectiveSwitches(true, true, true, false);
        var resolver = new MediaPlaneCameraMediaOriginResolver(
            inner,
            paths,
            new Go2RtcRemuxClient(client, options, NullLogger<Go2RtcRemuxClient>.Instance),
            codecs ?? new MediaPlaneCameraCodecs(),
            options,
            MediaPlaneSwitchesTests.Over(
                switchesSee ?? options.Current,
                new StoredMediaPlaneSwitches(
                    asked.WebRtc, asked.Fmp4, asked.Transcoding, asked.ForceTranscode)),
            NullLogger<MediaPlaneCameraMediaOriginResolver>.Instance);

        return resolver.ResolveAsync(Instance, Camera, CancellationToken.None);
    }

    private static string ExpectedPath => MediaPlanePathNames.For(Instance, Camera);

    private static Cluster ACameraSending(string? codec)
    {
        var cluster = new Cluster();
        if (codec is not null)
        {
            cluster.Publishing[ExpectedPath] = codec;
        }

        return cluster;
    }

    [Fact]
    public async Task A_plugin_that_offered_no_ingest_keeps_its_own_media()
    {
        var own = new CameraMediaOrigin(new Uri("http://go2rtc.invalid:1984/"), "/api/frame.jpeg", "/api/stream.mp4");
        var cluster = new Cluster();

        var origin = await Resolve(cluster, Substitute.For<IReevePlugin>(), AnInnerResolver(own));

        origin.Should().BeSameAs(own);
        cluster.Calls.Should().BeEmpty("a camera that never asked for the plane must not be registered on it");
    }

    [Fact]
    public async Task Asks_the_plane_to_hold_a_camera_it_can_dial_itself()
    {
        var cluster = new Cluster();

        await Resolve(cluster, ACameraThePlaneCanDial(), AnInnerResolver());

        cluster.Calls.Single(call => call.Uri.Contains("/paths/add/", StringComparison.Ordinal))
            .Body.Should().Contain("\"sourceOnDemand\":false");
    }

    [Fact]
    public async Task Tells_the_remux_to_read_a_held_camera_only_once_the_plane_carries_it()
    {
        var cluster = new Cluster { NotReadyReads = 3 };
        var clock = new StepClock();

        var origin = await clock.DriveAsync(
            Resolve(cluster, ACameraThePlaneCanDial(), AnInnerResolver(), clock: clock), TimeSpan.FromMilliseconds(100));

        origin.Should().NotBeNull();
        cluster.PlaneWasCarryingWhenRemuxWasTold.Should().BeTrue();
    }

    [Fact]
    public async Task Tells_the_remux_to_read_a_held_camera_registered_by_another_replica_only_once_it_is_carried()
    {
        var cluster = new Cluster
        {
            NotReadyReads = 3,
            HeldByAnotherReplica = "rtsp://192.0.2.10:554/stream",
            HeldOpenByAnotherReplica = true,
        };
        var clock = new StepClock();

        var origin = await clock.DriveAsync(
            Resolve(cluster, ACameraThisReplicaDoesNotHold(), AnInnerResolver(), clock: clock),
            TimeSpan.FromMilliseconds(100));

        origin.Should().NotBeNull();
        cluster.PlaneWasCarryingWhenRemuxWasTold.Should().BeTrue();
    }

    [Fact]
    public async Task Leaves_a_camera_it_has_to_negotiate_for_on_demand()
    {
        var cluster = new Cluster();

        await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver());

        cluster.Calls.Single(call => call.Uri.Contains("/paths/add/", StringComparison.Ordinal))
            .Body.Should().Contain("\"sourceOnDemand\":true");
    }

    [Fact]
    public async Task A_plugin_that_offered_an_ingest_is_served_by_the_plane_instead_of_its_own()
    {
        var own = new CameraMediaOrigin(new Uri("http://go2rtc.invalid:1984/"), "/api/frame.jpeg", "/api/stream.mp4");

        var origin = await Resolve(new Cluster(), APlaneBackedCamera(), AnInnerResolver(own));

        origin.Should().NotBeSameAs(own);
        origin!.BaseUri.Should().Be(new Uri("http://remux.invalid:1984/"));
    }

    [Fact]
    public async Task Falls_back_to_the_plugins_own_media_when_the_plane_will_not_take_the_camera()
    {
        var own = new CameraMediaOrigin(new Uri("http://go2rtc.invalid:1984/"), "/api/frame.jpeg", "/api/stream.mp4");
        var cluster = new Cluster { RemuxTakesStreams = false };

        var origin = await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver(own));

        origin.Should().BeSameAs(own);
    }

    [Fact]
    public async Task Falls_back_to_the_plugins_own_media_where_no_plane_is_deployed()
    {
        var own = new CameraMediaOrigin(new Uri("http://go2rtc.invalid:1984/"), "/api/frame.jpeg", "/api/stream.mp4");

        var origin = await Resolve(
            new Cluster(), APlaneBackedCamera(), AnInnerResolver(own), remuxDeployed: false);

        origin.Should().BeSameAs(own);
    }

    [Fact]
    public async Task A_plane_backed_camera_gets_an_fmp4_stream_and_a_still()
    {
        var origin = await Resolve(new Cluster(), APlaneBackedCamera(), AnInnerResolver());

        origin.Should().NotBeNull();
        origin!.BaseUri.Should().Be(new Uri("http://remux.invalid:1984/"));
        origin.SupportsMse.Should().BeTrue();
        origin.SupportsSnapshot.Should().BeTrue();
        var reference = Uri.EscapeDataString(ExpectedPath);
        origin.ResolveMseUri()!.ToString().Should().Be($"http://remux.invalid:1984/api/stream.mp4?src={reference}");
        origin.ResolveSnapshotUri()!.ToString().Should().Be($"http://remux.invalid:1984/api/frame.jpeg?src={reference}");
    }

    [Fact]
    public async Task Registers_the_camera_on_the_plane_before_telling_the_remux_to_read_it()
    {
        var cluster = new Cluster();

        await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver());

        var registration = cluster.Calls.FindIndex(call => call.Uri.Contains("/paths/add/", StringComparison.Ordinal));
        var stream = cluster.Calls.FindIndex(call => call.Uri.Contains(":1984/api/streams", StringComparison.Ordinal));
        registration.Should().BeGreaterThanOrEqualTo(0);
        stream.Should().BeGreaterThan(registration);
    }

    [Fact]
    public async Task Points_the_remux_at_the_plane_and_not_at_the_camera()
    {
        var cluster = new Cluster();

        await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver());

        var stream = cluster.Calls.Single(call => call.Uri.Contains(":1984/api/streams", StringComparison.Ordinal));
        stream.Uri.Should().Contain(Uri.EscapeDataString($"rtsp://plane.invalid:8554/{ExpectedPath}"));
    }

    [Fact]
    public async Task Never_hands_the_remux_a_credential_it_would_hand_back()
    {
        var cluster = new Cluster();

        await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver());

        var stream = cluster.Calls.Single(call => call.Uri.Contains(":1984/api/streams", StringComparison.Ordinal));
        stream.Uri.Should().NotContain("plane-password");
        stream.Uri.Should().NotContain(Uri.EscapeDataString("plane-password"));
        stream.Uri.Should().NotContain("%40").And.NotContain("@");
    }

    [Fact]
    public async Task A_camera_the_plugin_does_not_put_on_the_plane_is_left_alone()
    {
        var cluster = new Cluster();

        var origin = await Resolve(cluster, Substitute.For<IReevePlugin>(), AnInnerResolver());

        origin.Should().BeNull();
        cluster.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Nothing_is_offered_when_no_remux_is_deployed()
    {
        var cluster = new Cluster();

        var origin = await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver(), remuxDeployed: false);

        origin.Should().BeNull();
        cluster.Calls.Should().BeEmpty("a camera must not be registered on the plane for a reader that does not exist");
    }

    [Fact]
    public async Task Nothing_is_offered_when_no_plane_is_deployed()
    {
        var cluster = new Cluster();

        var origin = await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver(), planeEnabled: false);

        origin.Should().BeNull();
        cluster.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_plane_that_will_not_take_the_camera_yields_no_url_at_all()
    {
        var origin = await Resolve(
            new Cluster { PlaneTakesRegistrations = false }, APlaneBackedCamera(), AnInnerResolver());

        origin.Should().BeNull();
    }

    [Fact]
    public async Task A_remux_that_will_not_take_the_stream_yields_no_url_at_all()
    {
        var origin = await Resolve(
            new Cluster { RemuxTakesStreams = false }, APlaneBackedCamera(), AnInnerResolver());

        origin.Should().BeNull();
    }

    [Fact]
    public async Task Offers_the_rung_for_a_camera_another_replica_registered()
    {
        var cluster = new Cluster
        {
            HeldByAnotherReplica = "http://198.51.100.4:8080/api/camera-plane/ingest/x/y",
        };

        var origin = await Resolve(cluster, ACameraThisReplicaDoesNotHold(), AnInnerResolver());

        origin.Should().NotBeNull();
        origin!.MseStreamPath.Should().Be($"/api/stream.mp4?src={Uri.EscapeDataString(ExpectedPath)}");
        cluster.Calls.Should().NotContain(call => call.Uri.Contains("/paths/add/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Offers_no_rung_for_a_camera_no_replica_registered()
    {
        var cluster = new Cluster();

        var origin = await Resolve(cluster, ACameraThisReplicaDoesNotHold(), AnInnerResolver());

        origin.Should().BeNull();
    }

    [Fact]
    public async Task A_plane_address_that_is_not_absolute_costs_the_rung_and_not_the_request()
    {
        var misconfigured = new Uri("127.0.0.1:8554", UriKind.RelativeOrAbsolute);
        misconfigured.IsAbsoluteUri.Should().BeFalse("otherwise this test proves nothing");

        var origin = await Resolve(new Cluster(), APlaneBackedCamera(), AnInnerResolver(), rtsp: misconfigured);

        origin.Should().BeNull();
    }

    [Fact]
    public async Task A_remux_address_that_is_not_absolute_registers_nothing_at_all()
    {
        var misconfigured = new Uri("127.0.0.1:1984", UriKind.RelativeOrAbsolute);
        misconfigured.IsAbsoluteUri.Should().BeFalse("otherwise this test proves nothing");
        var cluster = new Cluster();

        var origin = await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver(), remux: misconfigured);

        origin.Should().BeNull();
        cluster.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_plugin_that_faults_while_declaring_is_never_treated_as_held_elsewhere()
    {
        var cluster = new Cluster
        {
            HeldByAnotherReplica = "http://198.51.100.4:8080/api/camera-plane/ingest/x/y",
        };

        var origin = await Resolve(cluster, ACameraWhoseDeclarationThrows(), AnInnerResolver());

        origin.Should().BeNull();
        cluster.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_rtsp_address_carrying_a_credential_is_refused_rather_than_handed_on()
    {
        var cluster = new Cluster();

        var origin = await Resolve(
            cluster, APlaneBackedCamera(), AnInnerResolver(),
            rtsp: new Uri("rtsp://reeve:plane-password@plane.invalid:8554/"));

        origin.Should().BeNull();
        cluster.Calls.Should().BeEmpty();
    }

    private static string SourceHandedToTheRemux(Cluster cluster)
    {
        var write = cluster.Calls
            .Single(call => call.Uri.Contains(":1984/api/streams?", StringComparison.Ordinal)).Uri;
        var marker = write.IndexOf("&src=", StringComparison.Ordinal);
        marker.Should().BeGreaterThanOrEqualTo(0, "the remux was written to without a src at all: {0}", write);
        return Uri.UnescapeDataString(write[(marker + 5)..]);
    }

    [Fact]
    public async Task Passes_through_a_camera_the_browser_can_already_play()
    {
        var cluster = ACameraSending("H264");

        await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver());

        SourceHandedToTheRemux(cluster).Should().Contain($"rtsp://plane.invalid:8554/{ExpectedPath}");
        SourceHandedToTheRemux(cluster).Should().NotContain("ffmpeg:");
    }

    [Fact]
    public async Task Re_encodes_a_camera_the_browser_cannot_play()
    {
        var cluster = ACameraSending("H265");

        await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver());

        SourceHandedToTheRemux(cluster).Should().StartWith("ffmpeg:");
        SourceHandedToTheRemux(cluster).Should().Contain("#video=h264");
    }

    [Fact]
    public async Task Re_encodes_a_camera_the_browser_could_already_play_when_forcing()
    {
        var cluster = ACameraSending("H264");

        await Resolve(
            cluster,
            APlaneBackedCamera(),
            AnInnerResolver(),
            switches: new MediaPlaneEffectiveSwitches(
                WebRtc: true, Fmp4: true, Transcoding: true, ForceTranscode: true));

        SourceHandedToTheRemux(cluster).Should().StartWith("ffmpeg:");
        SourceHandedToTheRemux(cluster).Should().Contain("#video=h264");
    }

    [Fact]
    public async Task Forcing_asked_for_with_re_encoding_off_still_passes_a_playable_camera_through()
    {
        var cluster = ACameraSending("H264");

        var origin = await Resolve(
            cluster,
            APlaneBackedCamera(),
            AnInnerResolver(),
            switches: new MediaPlaneEffectiveSwitches(
                WebRtc: true, Fmp4: true, Transcoding: false, ForceTranscode: true));

        origin.Should().NotBeNull("the rung is still served — forcing cannot outlive re-encoding");
        SourceHandedToTheRemux(cluster).Should().NotContain("ffmpeg:");
    }

    [Fact]
    public async Task Passes_through_a_camera_the_plane_will_not_describe()
    {
        var cluster = ACameraSending(null);

        await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver());

        SourceHandedToTheRemux(cluster).Should().NotContain("ffmpeg:");
    }

    [Fact]
    public async Task Asks_for_hardware_only_where_a_card_was_bound()
    {
        var withCard = ACameraSending("H265");
        await Resolve(withCard, APlaneBackedCamera(), AnInnerResolver(), encoderHardware: "qsv");
        SourceHandedToTheRemux(withCard).Should().Contain(
            "#hardware=qsv", "the operator's card must reach go2rtc, not the one the chart happens to render");

        var withoutCard = ACameraSending("H265");
        await Resolve(withoutCard, APlaneBackedCamera(), AnInnerResolver());
        SourceHandedToTheRemux(withoutCard).Should().NotContain("#hardware");
    }

    [Fact]
    public async Task Re_encodes_a_camera_the_plane_described_once_and_will_not_describe_now()
    {
        var codecs = new MediaPlaneCameraCodecs();
        await Resolve(ACameraSending("H265"), APlaneBackedCamera(), AnInnerResolver(), codecs: codecs);

        var gone = ACameraSending(null);
        await Resolve(gone, APlaneBackedCamera(), AnInnerResolver(), codecs: codecs);

        SourceHandedToTheRemux(gone).Should().StartWith("ffmpeg:");
    }

    [Fact]
    public async Task Forgets_what_a_camera_used_to_send_the_moment_the_plane_says_otherwise()
    {
        var codecs = new MediaPlaneCameraCodecs();
        await Resolve(ACameraSending("H265"), APlaneBackedCamera(), AnInnerResolver(), codecs: codecs);

        var now = ACameraSending("H264");
        await Resolve(now, APlaneBackedCamera(), AnInnerResolver(), codecs: codecs);
        SourceHandedToTheRemux(now).Should().NotContain("ffmpeg:");

        var silent = ACameraSending(null);
        await Resolve(silent, APlaneBackedCamera(), AnInnerResolver(), codecs: codecs);
        SourceHandedToTheRemux(silent).Should().NotContain("ffmpeg:", "the H265 memory was replaced, not stacked");
    }

    [Fact]
    public async Task Reads_a_padded_hardware_setting_as_the_card_it_names()
    {
        var cluster = ACameraSending("H265");

        await Resolve(cluster, APlaneBackedCamera(), AnInnerResolver(), encoderHardware: "  vaapi  ");

        SourceHandedToTheRemux(cluster).Should().EndWith("#hardware=vaapi");
    }

    [Fact]
    public async Task With_fmp4_switched_off_the_camera_keeps_the_rung_it_had()
    {
        var plugin = APlaneBackedCamera();
        var fallback = new CameraMediaOrigin(new Uri("http://workload.invalid/"), "/snap.jpg", null);

        var origin = await Resolve(
            ACameraSending("H264"), plugin, AnInnerResolver(fallback),
            switches: new MediaPlaneEffectiveSwitches(WebRtc: true, Fmp4: false, Transcoding: true, ForceTranscode: false));

        origin.Should().Be(fallback);
    }

    [Fact]
    public async Task With_transcoding_switched_off_a_non_h264_camera_loses_the_fmp4_rung()
    {
        var origin = await Resolve(
            ACameraSending("H265"), APlaneBackedCamera(), AnInnerResolver(),
            switches: new MediaPlaneEffectiveSwitches(WebRtc: true, Fmp4: true, Transcoding: false, ForceTranscode: false));

        origin.Should().BeNull();
    }

    [Fact]
    public async Task With_transcoding_switched_off_an_h264_camera_is_unaffected()
    {
        var origin = await Resolve(
            ACameraSending("H264"), APlaneBackedCamera(), AnInnerResolver(),
            switches: new MediaPlaneEffectiveSwitches(WebRtc: true, Fmp4: true, Transcoding: false, ForceTranscode: false));

        origin.Should().NotBeNull();
    }

    [Fact]
    public async Task A_camera_that_declares_no_plane_ingest_is_untouched_by_any_switch()
    {
        var fallback = new CameraMediaOrigin(new Uri("http://workload.invalid/"), "/snap.jpg", "/stream.mp4");

        var origin = await Resolve(
            new Cluster(), Substitute.For<IReevePlugin>(), AnInnerResolver(fallback),
            switches: new MediaPlaneEffectiveSwitches(false, false, false, false));

        origin.Should().Be(fallback);
    }

    [Fact]
    public async Task The_rung_is_gated_on_the_deployments_reading_and_not_on_the_stored_one()
    {
        var cluster = ACameraSending("H264");

        var origin = await Resolve(
            cluster, APlaneBackedCamera(), AnInnerResolver(),
            switches: new MediaPlaneEffectiveSwitches(true, true, true, false),
            switchesSee: MediaPlaneSwitchesTests.ADeployedPlane(remux: false));

        origin.Should().BeNull("the stored reading says fMP4 is on for a deployment that renders no remux");
        cluster.Calls.Should().BeEmpty();
    }
}
