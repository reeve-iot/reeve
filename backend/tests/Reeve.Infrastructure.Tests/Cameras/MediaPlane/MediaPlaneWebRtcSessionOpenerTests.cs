using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneWebRtcSessionOpenerTests
{
    private static readonly Guid Instance = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private const string ViewerOffer = "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n";
    private const string PlaneAnswer = "v=0\r\no=- 2 2 IN IP4 0.0.0.0\r\ns=-\r\na=candidate:1 1 udp 1 203.0.113.9 8189 typ host\r\n";

    public interface IPullablePlugin : IReevePlugin, ICameraPlaneIngestSource;

    public interface IWebRtcPlugin : IReevePlugin, ICameraWebRtcSource;

    private sealed record Call(HttpMethod Method, string Path, string Body, string? Credential);

    private sealed class Plane : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        public bool TakesRegistrations { get; set; } = true;

        public string? HeldSource { get; set; }

        public bool HeldOpen { get; set; }
        public int NotReadyReads { get; set; }

        public HttpStatusCode ViewerStatus { get; set; } = HttpStatusCode.Created;

        public string? ViewerLocation { get; set; }

        private readonly HashSet<string> added = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(new Call(request.Method, path, body, request.Headers.Authorization?.ToString()));

            if (HeldSource is null && path.StartsWith("/v3/paths/get/", StringComparison.Ordinal)
                && added.Contains(path["/v3/paths/get/".Length..]))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ready\":" + (NotReadyReads-- > 0 ? "false" : "true") + "}"),
                };
            }

            if (path.Contains("/paths/get/", StringComparison.Ordinal))
            {
                return HeldSource is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"source\":\"" + HeldSource + "\""
                            + (HeldOpen ? ",\"sourceOnDemand\":false" : string.Empty)
                            + ",\"ready\":"
                            + (!path.Contains("/config/", StringComparison.Ordinal) && NotReadyReads-- > 0 ? "false" : "true")
                            + "}"),
                    };
            }

            if (path.StartsWith("/v3/", StringComparison.Ordinal))
            {
                if (TakesRegistrations && path.StartsWith("/v3/config/paths/add/", StringComparison.Ordinal))
                {
                    added.Add(path["/v3/config/paths/add/".Length..]);
                }

                return new HttpResponseMessage(TakesRegistrations ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
            }

            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (ViewerStatus != HttpStatusCode.Created)
            {
                return new HttpResponseMessage(ViewerStatus);
            }

            var answered = new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(PlaneAnswer),
            };
            answered.Headers.Location = ViewerLocation is null
                ? new Uri($"{path}/9f2c", UriKind.Relative)
                : new Uri(ViewerLocation);
            return answered;
        }
    }

    private sealed class Sink : ICameraSignalSink
    {
        public List<CameraSignal> Signals { get; } = [];

        public ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default)
        {
            Signals.Add(signal);
            return ValueTask.CompletedTask;
        }
    }

    private static IPluginInstanceManager Holding(IReevePlugin? plugin)
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(Instance).Returns(plugin);
        return manager;
    }

    private static IPullablePlugin APulledCamera(string address = "rtsp://camera.invalid:554/stream")
    {
        var plugin = Substitute.For<IPullablePlugin>();
        plugin.GetPlaneIngestAsync("cam-1", Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(
                CameraPlaneIngest.Pull(new Uri(address), "operator", "p@ss word/1")));
        return plugin;
    }

    private static IPullablePlugin AHostNegotiatedCamera()
    {
        var plugin = Substitute.For<IPullablePlugin>();
        plugin.GetPlaneIngestAsync("cam-1", Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(CameraPlaneIngest.HostNegotiated));
        return plugin;
    }

    private const string IngestSecret = "an-ingest-secret-no-installation-shares";

    private static MediaPlaneIngestSessions NoSessions() =>
        new(8, NullLogger<MediaPlaneIngestSessions>.Instance);

    private static MediaPlaneWebRtcSessionOpener Opener(
        Plane plane,
        IReevePlugin? plugin,
        ICameraWebRtcSessionOpener inner,
        bool enabled = true,
        bool servesIngest = true,
        MediaPlaneIngestSessions? held = null,
        string ingestAddress = "http://198.51.100.4:8080/",
        MediaPlaneEffectiveSwitches? switches = null,
        StepClock? clock = null,
        MediaPlaneSettings? switchesSee = null)
    {
        var options = FixedMediaPlaneSettings.Of(new MediaPlaneSettings
        {
            ControlAddress = enabled ? new Uri("http://plane.invalid:9997/") : null,
            SignallingAddress = enabled ? new Uri("http://plane.invalid:8889/") : null,
            Username = enabled ? "reeve" : null,
            Password = enabled ? "plane-password" : null,
            IngestAddress = servesIngest ? new Uri(ingestAddress) : null,
            IngestSecret = servesIngest ? IngestSecret : null,
        });

        return new MediaPlaneWebRtcSessionOpener(
            inner,
            new MediaPlaneCameraPaths(
                Holding(plugin),
                new MediaMtxControlClient(new HttpClient(plane), options, new MediaPlaneAddRefusals(TimeProvider.System), new MediaPlaneUnreadyPaths(clock ?? TimeProvider.System), new MediaPlaneRegisteredCredentials(), NullLogger<MediaMtxControlClient>.Instance),
                options,
                MediaPlaneCameraPathsTests.NoPeers(),
                NullLogger<MediaPlaneCameraPaths>.Instance),
            new MediaPlaneWhepClient(new HttpClient(plane), options, NullLogger<MediaPlaneWhepClient>.Instance),
            held ?? NoSessions(),
            MediaPlaneSwitchesTests.Over(switchesSee ?? options.Current, Asked(switches)),
            Substitute.For<IViewerNegotiationRecorder>(),
            Substitute.For<ISystemClock>(),
            NullLogger<MediaPlaneWebRtcSessionOpener>.Instance);
    }

    private static StoredMediaPlaneSwitches Asked(MediaPlaneEffectiveSwitches? switches) =>
        switches is null
            ? new StoredMediaPlaneSwitches(true, true, true)
            : new StoredMediaPlaneSwitches(switches.WebRtc, switches.Fmp4, switches.Transcoding, switches.ForceTranscode);

    private static MediaPlaneEffectiveSwitches Off(bool webRtc) => new(!webRtc, true, true, false);

    private static CameraWebRtcSessionOptions AnOffer() => new();

    private static Task<CameraWebRtcOpening> Open(
        Plane plane,
        IReevePlugin? plugin,
        ICameraWebRtcSessionOpener inner,
        ICameraSignalSink sink,
        bool enabled = true,
        bool servesIngest = true,
        CameraWebRtcSessionOptions? options = null,
        MediaPlaneIngestSessions? held = null,
        string ingestAddress = "http://198.51.100.4:8080/") =>
        Opener(plane, plugin, inner, enabled, servesIngest, held, ingestAddress)
            .OpenAsync(Instance, "cam-1", options ?? AnOffer(), sink, CancellationToken.None);

    private static string RegisteredSource(Plane plane) =>
        plane.Calls.Single(c => c.Path.Contains("/paths/add/", StringComparison.Ordinal)).Body;

    private static ICameraWebRtcSessionOpener AnInnerOpener(
        ICameraWebRtcSession? session = null,
        bool couldNegotiate = true)
    {
        var inner = Substitute.For<ICameraWebRtcSessionOpener>();
        inner.CanNegotiateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(couldNegotiate));
        inner.OpenAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Any<ICameraSignalSink>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(
                session is null ? CameraWebRtcOpening.NotSupported : CameraWebRtcOpening.Open(session)));
        return inner;
    }

    [Fact]
    public async Task Registers_the_declared_camera_before_a_viewer_can_be_answered()
    {
        var plane = new Plane();

        var opened = await Open(plane, APulledCamera(), AnInnerOpener(), new Sink());

        opened.Session.Should().NotBeNull();
        plane.Calls.Should().ContainSingle(call => call.Method == HttpMethod.Post)
            .Which.Path.Should().StartWith("/v3/config/paths/add/reeve-");
    }

    [Fact]
    public async Task Sends_the_viewers_offer_to_the_plane_verbatim()
    {
        var plane = new Plane();
        var opened = await Open(plane, APulledCamera(), AnInnerOpener(), new Sink());

        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        var whep = plane.Calls.Should().ContainSingle(call => call.Path.EndsWith("/whep", StringComparison.Ordinal))
            .Subject;
        whep.Method.Should().Be(HttpMethod.Post);
        whep.Body.Should().Be(ViewerOffer);
    }

    [Fact]
    public async Task Answers_the_viewer_with_the_sdp_the_plane_returned()
    {
        var sink = new Sink();
        var opened = await Open(new Plane(), APulledCamera(), AnInnerOpener(), sink);

        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        sink.Signals.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Kind = CameraSignalKind.Answer, Sdp = PlaneAnswer });
    }

    [Fact]
    public async Task An_answer_from_the_plane_says_the_plane_produced_it()
    {
        var sink = new Sink();
        var opened = await Open(new Plane(), APulledCamera(), AnInnerOpener(), sink);

        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        sink.Signals.Should().ContainSingle().Which.Via.Should().Be(CameraAnswerVia.MediaPlane);
    }

    [Fact]
    public async Task Ignores_a_viewers_candidate_without_ending_the_session()
    {
        var plane = new Plane();
        var sink = new Sink();
        var opened = await Open(plane, APulledCamera(), AnInnerOpener(), sink);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));
        var afterOffer = plane.Calls.Count;

        await opened.Session.SendAsync(new CameraSignal(
            CameraSignalKind.Candidate, Candidate: "candidate:1 1 udp 1 192.0.2.7 5000 typ host", SdpMid: "0"));

        plane.Calls.Should().HaveCount(afterOffer);
        sink.Signals.Should().NotContain(signal => signal.Kind == CameraSignalKind.End);
    }

    [Fact]
    public async Task Ends_the_session_on_the_plane_when_the_viewer_goes_away()
    {
        var plane = new Plane();
        var opened = await Open(plane, APulledCamera(), AnInnerOpener(), new Sink());
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        await opened.Session.DisposeAsync();

        plane.Calls.Should().ContainSingle(call => call.Method == HttpMethod.Delete)
            .Which.Path.Should().EndWith("/whep/9f2c");
    }

    [Fact]
    public async Task Tells_the_viewer_why_the_camera_could_not_answer_either_rather_than_throwing()
    {
        var sink = new Sink();
        var opened = await Open(
            new Plane { ViewerStatus = HttpStatusCode.InternalServerError }, APulledCamera(), AnInnerOpener(), sink);

        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        sink.Signals.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new
            {
                Kind = CameraSignalKind.End,
                EndReason = CameraEndReason.Unsupported,
            });
    }

    [Fact]
    public async Task A_camera_that_refuses_the_fallback_says_so_in_its_own_words()
    {
        var sink = new Sink();
        var inner = Substitute.For<ICameraWebRtcSessionOpener>();
        inner.CanNegotiateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        inner.OpenAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Any<ICameraSignalSink>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(
                CameraWebRtcOpening.Refused(CameraEndReason.Busy, "Someone else is watching this camera")));

        var opened = await Open(
            new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable }, AHostNegotiatedCamera(), inner, sink);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        sink.Signals.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new
            {
                Kind = CameraSignalKind.End,
                EndReason = CameraEndReason.Busy,
                Reason = "Someone else is watching this camera",
            });
    }

    [Fact]
    public async Task A_camera_that_says_it_cannot_negotiate_is_never_asked_to_allocate()
    {
        var sink = new Sink();
        var direct = new DirectSession(sink);
        var inner = AnInnerOpener(direct, couldNegotiate: false);

        var opened = await Open(
            new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable }, AHostNegotiatedCamera(), inner, sink);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        direct.Received.Should().BeEmpty();
        await inner.DidNotReceive().OpenAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CameraWebRtcSessionOptions>(),
            Arg.Any<ICameraSignalSink>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Leaves_a_camera_the_plane_cannot_pull_to_the_plugin()
    {
        var plane = new Plane();
        var inner = AnInnerOpener(Substitute.For<ICameraWebRtcSession>());

        var opened = await Open(plane, Substitute.For<IWebRtcPlugin>(), inner, new Sink());

        opened.Session.Should().NotBeNull();
        plane.Calls.Should().BeEmpty();
        await inner.Received(1).OpenAsync(
            Instance, "cam-1", Arg.Any<CameraWebRtcSessionOptions>(), Arg.Any<ICameraSignalSink>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Leaves_a_camera_whose_origin_is_not_rtsp_to_the_plugin()
    {
        var plane = new Plane();
        var inner = AnInnerOpener(Substitute.For<ICameraWebRtcSession>());

        await Open(plane, APulledCamera("http://camera.invalid/stream.m3u8"), inner, new Sink());

        plane.Calls.Should().BeEmpty();
        await inner.Received(1).OpenAsync(
            Instance, "cam-1", Arg.Any<CameraWebRtcSessionOptions>(), Arg.Any<ICameraSignalSink>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Leaves_a_camera_whose_declared_address_has_no_host_to_the_plugin()
    {
        var plane = new Plane();
        var inner = AnInnerOpener(Substitute.For<ICameraWebRtcSession>());

        await Open(plane, APulledCamera("rtsp:stream"), inner, new Sink());

        plane.Calls.Should().BeEmpty();
        await inner.Received(1).OpenAsync(
            Instance, "cam-1", Arg.Any<CameraWebRtcSessionOptions>(), Arg.Any<ICameraSignalSink>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Sends_the_plane_the_credential_it_knows_the_backend_by()
    {
        var plane = new Plane();
        var opened = await Open(plane, APulledCamera(), AnInnerOpener(), new Sink());

        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        plane.Calls.Should().NotBeEmpty().And.OnlyContain(call => call.Credential == "Basic cmVldmU6cGxhbmUtcGFzc3dvcmQ=");
    }

    [Fact]
    public async Task Ignores_a_viewer_session_the_plane_puts_on_another_host()
    {
        var plane = new Plane { ViewerLocation = "http://elsewhere.invalid/whep/9f2c" };
        var opened = await Open(plane, APulledCamera(), AnInnerOpener(), new Sink());
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        await opened.Session.DisposeAsync();

        plane.Calls.Should().NotContain(call => call.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task Leaves_every_camera_to_the_plugin_when_no_plane_is_deployed()
    {
        var plane = new Plane();
        var inner = AnInnerOpener(Substitute.For<ICameraWebRtcSession>());

        await Open(plane, APulledCamera(), inner, new Sink(), enabled: false);

        plane.Calls.Should().BeEmpty();
        await inner.Received(1).OpenAsync(
            Instance, "cam-1", Arg.Any<CameraWebRtcSessionOptions>(), Arg.Any<ICameraSignalSink>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Falls_back_to_the_plugin_when_the_plane_refuses_the_registration()
    {
        var inner = AnInnerOpener(Substitute.For<ICameraWebRtcSession>());

        var opened = await Open(
            new Plane { TakesRegistrations = false }, APulledCamera(), inner, new Sink());

        opened.Session.Should().NotBeNull();
        await inner.Received(1).OpenAsync(
            Instance, "cam-1", Arg.Any<CameraWebRtcSessionOptions>(), Arg.Any<ICameraSignalSink>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Advertises_webrtc_for_a_camera_only_the_plane_can_carry()
    {
        var inner = Substitute.For<ICameraWebRtcSessionOpener>();
        inner.CanNegotiateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));

        var negotiates = await Opener(new Plane(), APulledCamera(), inner)
            .CanNegotiateAsync(Instance, "cam-1", CancellationToken.None);

        negotiates.Should().BeTrue();
    }

    [Fact]
    public async Task Falls_back_to_the_plugin_when_declaring_an_origin_fails()
    {
        var plugin = Substitute.For<IPullablePlugin>();
        plugin.GetPlaneIngestAsync("cam-1", Arg.Any<CancellationToken>())
            .Returns<ValueTask<CameraPlaneIngest?>>(_ => throw new InvalidOperationException("no device"));
        var inner = AnInnerOpener(Substitute.For<ICameraWebRtcSession>());

        var opened = await Open(new Plane(), plugin, inner, new Sink());

        opened.Session.Should().NotBeNull();
        await inner.Received(1).OpenAsync(
            Instance, "cam-1", Arg.Any<CameraWebRtcSessionOptions>(), Arg.Any<ICameraSignalSink>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_camera_with_no_address_is_registered_as_a_pull_from_this_backend()
    {
        var plane = new Plane();

        await Open(plane, AHostNegotiatedCamera(), AnInnerOpener(), new Sink());

        RegisteredSource(plane).Should().Contain("whep://").And.Contain("198.51.100.4:8080");
        RegisteredSource(plane).Should().Contain(MediaPlaneIngestRoute.Reference("cam-1"));
    }

    [Fact]
    public async Task The_registered_address_carries_the_credential_this_backend_will_check()
    {
        var plane = new Plane();
        var path = MediaPlanePathNames.For(Instance, "cam-1");

        await Open(plane, AHostNegotiatedCamera(), AnInnerOpener(), new Sink());

        RegisteredSource(plane)
            .Should().Contain($"{path}:{new MediaPlaneIngestCredential(IngestSecret).PasswordFor(path)}@");
    }

    [Fact]
    public async Task A_backend_that_serves_no_ingest_leaves_such_a_camera_to_the_plugin()
    {
        var plane = new Plane();
        var inner = AnInnerOpener();

        await Open(plane, AHostNegotiatedCamera(), inner, new Sink(), servesIngest: false);

        plane.Calls.Should().BeEmpty();
        await inner.Received(1).OpenAsync(
            Instance, "cam-1", Arg.Any<CameraWebRtcSessionOptions>(), Arg.Any<ICameraSignalSink>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_host_negotiated_camera_still_gives_the_viewer_a_plane_session()
    {
        var opening = await Open(new Plane(), AHostNegotiatedCamera(), AnInnerOpener(), new Sink());

        opening.Session.Should().NotBeNull();
    }
    private sealed class DirectSession(Sink sink) : ICameraWebRtcSession
    {
        public List<CameraSignal> Received { get; } = [];

        public bool Disposed { get; private set; }

        public async ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
        {
            Received.Add(signal);
            if (signal.Kind == CameraSignalKind.Offer)
            {
                await sink.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Sdp: "v=0\r\ndirect\r\n"), cancellationToken);
            }
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_plane_that_will_not_answer_the_viewer_falls_back_to_the_transport_it_replaced()
    {
        var plane = new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable };
        var sink = new Sink();
        var direct = new DirectSession(sink);

        var opened = await Open(plane, AHostNegotiatedCamera(), AnInnerOpener(direct), sink);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        direct.Received.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.Offer);
        sink.Signals.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.Answer);
        sink.Signals.Should().NotContain(signal => signal.Kind == CameraSignalKind.End);
        sink.Signals.Should().NotBeEmpty().And.OnlyContain(signal => signal.Via == null);
    }

    [Fact]
    public async Task Candidates_reach_the_transport_it_fell_back_to()
    {
        var plane = new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable };
        var sink = new Sink();
        var direct = new DirectSession(sink);

        var opened = await Open(plane, AHostNegotiatedCamera(), AnInnerOpener(direct), sink);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));
        await opened.Session.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "candidate:1 1 udp 1 203.0.113.7 9 typ host"));

        direct.Received.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.Candidate);
    }

    [Fact]
    public async Task The_viewers_reason_for_leaving_reaches_the_camera_it_fell_back_to()
    {
        var plane = new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable };
        var sink = new Sink();
        var direct = new DirectSession(sink);

        var opened = await Open(plane, AHostNegotiatedCamera(), AnInnerOpener(direct), sink);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));
        await opened.Session.SendAsync(new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.HungUp));

        direct.Received.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.End)
            .Which.EndReason.Should().Be(CameraEndReason.HungUp);
        direct.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Disposing_after_a_fallback_disposes_what_it_fell_back_to()
    {
        var plane = new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable };
        var sink = new Sink();
        var direct = new DirectSession(sink);

        var opened = await Open(plane, AHostNegotiatedCamera(), AnInnerOpener(direct), sink);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));
        await opened.Session.DisposeAsync();

        direct.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_refused_viewer_with_no_transport_underneath_is_ended_and_nothing_is_torn_down()
    {
        var plane = new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable };
        var sink = new Sink();

        var opened = await Open(plane, AHostNegotiatedCamera(), AnInnerOpener(), sink);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));
        await opened.Session.DisposeAsync();

        sink.Signals.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.End);
        sink.Signals.Should().NotContain(signal => signal.Kind == CameraSignalKind.Answer);
        plane.Calls.Should().NotContain(call => call.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task A_plane_that_answers_is_the_peer_and_the_camera_is_never_touched()
    {
        var sink = new Sink();
        var direct = new DirectSession(sink);
        var inner = AnInnerOpener(direct);

        var opened = await Open(new Plane(), AHostNegotiatedCamera(), inner, sink);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        sink.Signals.Should().ContainSingle()
            .Which.Sdp.Should().Be(PlaneAnswer);
        direct.Received.Should().BeEmpty();
        await inner.DidNotReceive().OpenAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CameraWebRtcSessionOptions>(),
            Arg.Any<ICameraSignalSink>(), Arg.Any<CancellationToken>());
        await inner.DidNotReceive().CanNegotiateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_camera_is_opened_for_the_same_viewer_the_plane_refused()
    {
        var sink = new Sink();
        var offered = AnOffer();
        var inner = AnInnerOpener(new DirectSession(sink));

        var opened = await Open(
            new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable }, AHostNegotiatedCamera(), inner, sink,
            options: offered);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        await inner.Received(1).OpenAsync(
            Instance, "cam-1", offered,
            Arg.Is<ICameraSignalSink>(given => ReferenceEquals(given, sink)),
            Arg.Any<CancellationToken>());
    }


    [Fact]
    public async Task A_camera_the_plane_dials_itself_also_keeps_the_transport_it_had()
    {
        var sink = new Sink();
        var direct = new DirectSession(sink);

        var opened = await Open(
            new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable }, APulledCamera(), AnInnerOpener(direct), sink);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        direct.Received.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.Offer);
        sink.Signals.Should().NotContain(signal => signal.Kind == CameraSignalKind.End);
    }

    [Theory]
    [InlineData("http://198.51.100.4:8080/", "whep://")]
    [InlineData("https://198.51.100.4:8443/", "wheps://")]
    public async Task The_pull_address_keeps_the_scheme_the_ingest_address_was_given(string ingest, string expected)
    {
        var plane = new Plane();

        await Open(plane, AHostNegotiatedCamera(), AnInnerOpener(), new Sink(), ingestAddress: ingest);

        RegisteredSource(plane).Should().Contain(expected);
    }

    [Fact]
    public async Task An_ingest_address_the_plane_cannot_pull_over_leaves_the_camera_to_the_plugin()
    {
        var plane = new Plane();
        var inner = AnInnerOpener();

        await Open(plane, AHostNegotiatedCamera(), inner, new Sink(), ingestAddress: "ws://198.51.100.4:8080/");

        plane.Calls.Should().BeEmpty();
        await inner.Received(1).OpenAsync(
            Instance, "cam-1", Arg.Any<CameraWebRtcSessionOptions>(), Arg.Any<ICameraSignalSink>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_viewer_does_not_fall_back_onto_a_camera_this_replica_is_already_pulling()
    {
        var plane = new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable };
        var sink = new Sink();
        var direct = new DirectSession(sink);
        var held = NoSessions();
        held.Add(Instance, "cam-1", new DirectSession(sink));

        var opened = await Open(plane, AHostNegotiatedCamera(), AnInnerOpener(direct), sink, held: held);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        direct.Received.Should().BeEmpty();
        sink.Signals.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.End)
            .Which.EndReason.Should().Be(CameraEndReason.OutOfResources);
    }

    [Fact]
    public async Task A_viewer_still_falls_back_when_the_held_session_belongs_to_another_camera()
    {
        var plane = new Plane { ViewerStatus = HttpStatusCode.ServiceUnavailable };
        var sink = new Sink();
        var direct = new DirectSession(sink);
        var held = NoSessions();
        held.Add(Instance, "cam-2", new DirectSession(sink));

        var opened = await Open(plane, AHostNegotiatedCamera(), AnInnerOpener(direct), sink, held: held);
        await opened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

        direct.Received.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.Offer);
    }

    private static IPullablePlugin ACameraThisReplicaDoesNotHold()
    {
        var plugin = Substitute.For<IPullablePlugin>();
        plugin.GetPlaneIngestAsync("cam-1", Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(null));
        return plugin;
    }

    private const string HeldByAnotherReplica = "http://198.51.100.4:8080/api/camera-plane/ingest/x/y";

    [Fact]
    public async Task Advertises_a_camera_the_plane_holds_for_a_replica_that_did_not_register_it()
    {
        var plane = new Plane { HeldSource = HeldByAnotherReplica };

        var negotiates = await Opener(plane, ACameraThisReplicaDoesNotHold(), AnInnerOpener(couldNegotiate: false))
            .CanNegotiateAsync(Instance, "cam-1", CancellationToken.None);

        negotiates.Should().BeTrue();
    }

    [Fact]
    public async Task Serves_a_viewer_from_the_path_another_replica_registered()
    {
        var plane = new Plane { HeldSource = HeldByAnotherReplica };
        var sink = new Sink();

        var opening = await Open(plane, ACameraThisReplicaDoesNotHold(), AnInnerOpener(couldNegotiate: false), sink);

        opening.Session.Should().NotBeNull();
        plane.Calls.Should().NotContain(call => call.Path.Contains("/paths/add/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Opens_a_viewer_on_a_held_path_registered_elsewhere_only_once_the_plane_carries_it()
    {
        var plane = new Plane { HeldSource = HeldByAnotherReplica, HeldOpen = true, NotReadyReads = 3 };
        var clock = new StepClock();

        var opening = await clock.DriveAsync(
            Opener(plane, ACameraThisReplicaDoesNotHold(), AnInnerOpener(couldNegotiate: false), clock: clock)
                .OpenAsync(Instance, "cam-1", AnOffer(), new Sink(), CancellationToken.None),
            TimeSpan.FromMilliseconds(100));

        opening.Session.Should().NotBeNull();
        plane.NotReadyReads.Should().BeLessThan(0, "the viewer was opened only after a read said the path was ready");
    }

    [Fact]
    public async Task Advertising_a_held_path_registered_elsewhere_does_not_wait_for_it()
    {
        var plane = new Plane { HeldSource = HeldByAnotherReplica, HeldOpen = true, NotReadyReads = 1000 };

        var negotiates = await Opener(plane, ACameraThisReplicaDoesNotHold(), AnInnerOpener(couldNegotiate: false))
            .CanNegotiateAsync(Instance, "cam-1", CancellationToken.None);

        negotiates.Should().BeTrue();
        plane.NotReadyReads.Should().Be(1000, "the probe is allocation-free and never reads the runtime state");
    }

    [Fact]
    public async Task Never_asks_the_plane_about_a_camera_it_could_not_pull()
    {
        var plugin = Substitute.For<IPullablePlugin>();
        plugin.GetPlaneIngestAsync("cam-1", Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(
                CameraPlaneIngest.Pull(new Uri("http://camera.invalid/stream"), null, null)));
        var plane = new Plane { HeldSource = HeldByAnotherReplica };

        await Opener(plane, plugin, AnInnerOpener(couldNegotiate: false))
            .CanNegotiateAsync(Instance, "cam-1", CancellationToken.None);

        plane.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Leaves_a_camera_the_plane_does_not_hold_to_the_plugin()
    {
        var negotiates = await Opener(new Plane(), ACameraThisReplicaDoesNotHold(), AnInnerOpener(couldNegotiate: false))
            .CanNegotiateAsync(Instance, "cam-1", CancellationToken.None);

        negotiates.Should().BeFalse();
    }

    [Fact]
    public async Task With_webrtc_switched_off_a_plane_only_camera_negotiates_nothing()
    {
        var plane = new Plane();
        var opener = Opener(plane, APulledCamera(), AnInnerOpener(couldNegotiate: false), switches: Off(webRtc: true));

        (await opener.CanNegotiateAsync(Instance, "cam-1", CancellationToken.None)).Should().BeFalse();
        plane.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task With_webrtc_switched_off_a_plugin_that_negotiates_for_itself_still_does()
    {
        var inner = Substitute.For<ICameraWebRtcSessionOpener>();
        inner.CanNegotiateAsync(Instance, "cam-1", Arg.Any<CancellationToken>()).Returns(true);
        var opener = Opener(new Plane(), APulledCamera(), inner, switches: Off(webRtc: true));

        (await opener.CanNegotiateAsync(Instance, "cam-1", CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task With_webrtc_switched_off_an_open_is_refused_rather_than_relayed()
    {
        var plane = new Plane();
        var opener = Opener(plane, APulledCamera(), AnInnerOpener(), switches: Off(webRtc: true));

        var opening = await opener.OpenAsync(
            Instance, "cam-1", AnOffer(), Substitute.For<ICameraSignalSink>(), CancellationToken.None);

        opening.Session.Should().BeNull();
        opening.Reason.Should().Be(CameraEndReason.Unsupported);
        plane.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_rung_is_gated_on_the_deployments_reading_and_not_on_the_stored_one()
    {
        var plane = new Plane();
        var opener = Opener(
            plane, APulledCamera(), AnInnerOpener(couldNegotiate: false),
            switchesSee: new MediaPlaneSettings());

        (await opener.CanNegotiateAsync(Instance, "cam-1", CancellationToken.None))
            .Should().BeFalse("the stored reading says WebRTC is on for a plane nothing rendered");
        plane.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_open_is_gated_on_the_deployments_reading_and_not_on_the_stored_one()
    {
        var plane = new Plane();
        var opener = Opener(
            plane, APulledCamera(), AnInnerOpener(),
            switchesSee: new MediaPlaneSettings());

        var opening = await opener.OpenAsync(
            Instance, "cam-1", AnOffer(), Substitute.For<ICameraSignalSink>(), CancellationToken.None);

        opening.Session.Should().BeNull("the stored reading says WebRTC is on for a plane nothing rendered");
        plane.Calls.Should().BeEmpty();
    }
}
