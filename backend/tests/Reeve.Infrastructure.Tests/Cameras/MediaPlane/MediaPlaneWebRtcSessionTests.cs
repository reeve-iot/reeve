using Reeve.Application.Abstractions;
using Reeve.Application.Cameras.MediaPlane;
using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneWebRtcSessionTests
{
    private const string ViewerOffer = "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n";

    private sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    private sealed class WhepRecorder : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Body, string? ContentType)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, body, request.Content?.Headers.ContentType?.MediaType));
            return request.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("v=0\r\no=- 2 2 IN IP4 0.0.0.0\r\n"),
                    Headers = { Location = new Uri("/whep/session", UriKind.Relative) },
                }
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    internal sealed class RecordingRecorder : IViewerNegotiationRecorder
    {
        public List<ViewerNegotiationRecord> Records { get; } = [];

        public void Record(ViewerNegotiationRecord record) => Records.Add(record);
    }

    internal sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private static readonly DateTimeOffset Started = new(2026, 10, 20, 9, 30, 0, TimeSpan.Zero);

    private sealed class Sink : ICameraSignalSink
    {
        public List<CameraSignal> Signals { get; } = [];

        public ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default)
        {
            Signals.Add(signal);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Camera(ICameraSignalSink given) : ICameraWebRtcSession
    {
        public List<CameraSignal> Received { get; } = [];

        public int Disposals { get; private set; }

        public Exception? ThrowOnSend { get; init; }

        public TaskCompletionSource? HoldDispose { get; init; }

        public async ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
        {
            Received.Add(signal);
            if (ThrowOnSend is { } failure)
            {
                throw failure;
            }

            if (signal.Kind == CameraSignalKind.Offer)
            {
                await given.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Sdp: "v=0\r\ncamera\r\n"), cancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Disposals++;
            if (HoldDispose is { } held)
            {
                await held.Task;
            }
        }
    }

    private static MediaPlaneWhepClient ARefusingPlane()
    {
        var options = Options.Create(new CameraMediaPlaneOptions
        {
            Enabled = true,
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
            Password = "plane-password",
        });

        return new MediaPlaneWhepClient(new HttpClient(new Refusing()), options, NullLogger<MediaPlaneWhepClient>.Instance);
    }

    private static MediaPlaneWebRtcSession Session(
        Sink sink,
        Func<CancellationToken, Task<CameraWebRtcOpening>> fallback,
        Func<CancellationToken, Task<bool>>? probe = null,
        TimeSpan? closeDeadline = null,
        RecordingRecorder? recorder = null) =>
        new("cam", ARefusingPlane(), sink, NullLogger.Instance,
            probe ?? (_ => Task.FromResult(true)), fallback, recorder ?? new RecordingRecorder(),
            new FixedClock(Started), closeDeadline);

    private static MediaPlaneWebRtcSession SessionWithWhep(
        Sink sink, HttpMessageHandler handler, RecordingRecorder? recorder = null) =>
        new("cam", new MediaPlaneWhepClient(new HttpClient(handler), Options.Create(new CameraMediaPlaneOptions
        {
            Enabled = true,
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
            Password = "plane-password",
        }), NullLogger<MediaPlaneWhepClient>.Instance), sink, NullLogger.Instance,
            _ => Task.FromResult(true), _ => Task.FromResult(CameraWebRtcOpening.Refused(CameraEndReason.Unknown, "fallback")),
            recorder ?? new RecordingRecorder(), new FixedClock(Started));

    private static ValueTask Offer(MediaPlaneWebRtcSession session) =>
        session.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));

    [Fact]
    public async Task Forwards_viewer_candidates_in_order_as_one_mid_indexed_fragment_without_credentials()
    {
        var sink = new Sink();
        var recorder = new WhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx ufrag abcd", SdpMid: "video", SdpMLineIndex: 0));
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:two 1 udp 9 203.0.113.2 5001 typ srflx", SdpMid: "missing", SdpMLineIndex: 99));

        var patches = recorder.Requests.Where(request => request.Method == HttpMethod.Patch).ToArray();
        patches.Should().HaveCount(2);
        patches.Select(request => request.Body).Should().ContainInOrder(
            "m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\na=candidate:one 1 udp 10 203.0.113.1 5000 typ srflx ufrag abcd\r\n",
            "m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\na=candidate:two 1 udp 9 203.0.113.2 5001 typ srflx\r\n");
        patches.Should().NotBeEmpty().And.OnlyContain(request => request.ContentType == "application/trickle-ice-sdpfrag");
        patches.Should().NotBeEmpty().And.OnlyContain(request => !request.Body.Contains("ice-ufrag", StringComparison.OrdinalIgnoreCase)
            && !request.Body.Contains("ice-pwd", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Records_only_the_first_outcome_when_viewer_ice_is_configured()
    {
        var sink = new Sink();
        var session = SessionWithWhep(sink, new WhepRecorder());
        session.ReceiveViewerOutcome(new ViewerIceOutcome(ViewerIceResult.Connected, ViewerIcePair.Stun, true));
        session.Outcome.Should().BeNull();

        session.ConfigureViewerIce(true);
        var first = new ViewerIceOutcome(ViewerIceResult.FellBack, null, false);
        session.ReceiveViewerOutcome(first);
        session.ReceiveViewerOutcome(new ViewerIceOutcome(ViewerIceResult.Connected, ViewerIcePair.Relay, true));

        session.Outcome.Should().Be(first);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task A_candidate_forwarded_to_the_fallback_camera_is_not_collected_as_plane_viewer_facts()
    {
        var sink = new Sink();
        Camera? camera = null;
        await using var session = Session(sink, _ =>
        {
            camera = new Camera(sink);
            return Task.FromResult(CameraWebRtcOpening.Open(camera));
        });
        session.ConfigureViewerIce(true);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp:
            ViewerOffer + "a=candidate:offer 1 udp 10 203.0.113.1 5000 typ srflx\r\n"));
        var candidate = new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx");

        await session.SendAsync(candidate);

        camera!.Received.Should().Contain(candidate);
        session.ViewerHasSrflx.Should().BeFalse();
    }

    private sealed class PlaneWithSrflx(string planeAddress) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        $"v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=candidate:9 1 udp 10 {planeAddress} 9000 typ srflx\r\n"),
                    Headers = { Location = new Uri("/whep/session", UriKind.Relative) },
                }
                : new HttpResponseMessage(HttpStatusCode.NoContent));
    }

    [Theory]
    [InlineData("203.0.113.1", ViewerNetwork.Home)]
    [InlineData("198.51.100.7", ViewerNetwork.Outside)]
    public async Task A_configured_session_reads_the_network_from_a_srflx_the_viewer_trickles(
        string planeAddress, ViewerNetwork expected)
    {
        var sink = new Sink();
        await using var session = SessionWithWhep(sink, new PlaneWithSrflx(planeAddress));
        session.ConfigureViewerIce(true);
        await Offer(session);
        session.ViewerHasSrflx.Should().BeFalse();

        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx"));

        session.ViewerHasSrflx.Should().BeTrue();
        session.ViewerNetwork.Should().Be(expected);
    }

    [Fact]
    public async Task A_configured_session_reads_the_network_from_a_srflx_in_the_viewers_offer()
    {
        var sink = new Sink();
        await using var session = SessionWithWhep(sink, new PlaneWithSrflx("203.0.113.1"));
        session.ConfigureViewerIce(true);

        await session.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp:
            ViewerOffer + "a=candidate:one 1 udp 10 203.0.113.1 5000 typ srflx\r\n"));

        session.ViewerHasSrflx.Should().BeTrue();
        session.ViewerNetwork.Should().Be(ViewerNetwork.Home);
    }

    [Fact]
    public async Task An_unconfigured_session_collects_no_srflx_from_the_viewers_offer()
    {
        var sink = new Sink();
        await using var session = SessionWithWhep(sink, new PlaneWithSrflx("203.0.113.1"));

        await session.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp:
            ViewerOffer + "a=candidate:one 1 udp 10 203.0.113.1 5000 typ srflx\r\n"));

        session.ViewerHasSrflx.Should().BeFalse();
        session.ViewerNetwork.Should().Be(ViewerNetwork.Unknown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_mdns_candidate_reaches_the_fallback_camera_unchanged(bool configured)
    {
        var sink = new Sink();
        Camera? camera = null;
        await using var session = Session(sink, _ =>
        {
            camera = new Camera(sink);
            return Task.FromResult(CameraWebRtcOpening.Open(camera));
        });
        session.ConfigureViewerIce(configured);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: ViewerOffer));
        var candidate = new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:1 1 udp 2113937151 7f1c0a3e-1b2c-4d5e-8f90-a1b2c3d4e5f6.local 54321 typ host");

        await session.SendAsync(candidate);

        camera!.Received.Should().Contain(candidate);
        session.DroppedInvalidViewerCandidates.Should().Be(0);
    }

    [Fact]
    public async Task A_transient_patch_failure_is_retried_once_but_a_client_error_is_not()
    {
        var sink = new Sink();
        var recorder = new RetryWhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx"));
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "candidate:two 1 udp 9 203.0.113.2 5001 typ srflx"));

        recorder.PatchCount.Should().Be(3);
        session.FailedViewerCandidatePatches.Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, 1)]
    [InlineData(HttpStatusCode.BadGateway, 2)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(HttpStatusCode.GatewayTimeout, 2)]
    public async Task Retries_only_the_specified_server_failures(HttpStatusCode firstStatus, int expectedAttempts)
    {
        var sink = new Sink();
        var recorder = new PatchPolicyRecorder(firstStatus);
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx"));

        recorder.PatchCount.Should().Be(expectedAttempts);
        session.FailedViewerCandidatePatches.Should().Be(expectedAttempts == 1 ? 1 : 0);
    }

    [Fact]
    public async Task Retries_a_network_error_once()
    {
        var sink = new Sink();
        var recorder = new PatchPolicyRecorder(HttpStatusCode.BadRequest, throwNetwork: true);
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx"));

        recorder.PatchCount.Should().Be(2);
        session.FailedViewerCandidatePatches.Should().Be(0);
    }

    [Fact]
    public async Task Local_and_empty_candidates_are_not_patched()
    {
        var sink = new Sink();
        var recorder = new WhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:local 1 udp 10 camera.local 5000 typ host"));
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate));

        recorder.Requests.Select(request => request.Method).Should().Equal(HttpMethod.Post);
    }

    [Fact]
    public async Task Candidate_mid_selects_its_section_and_the_fragment_uses_the_section_index()
    {
        var sink = new Sink();
        var recorder = new WhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp:
            "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=mid:audio\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:video\r\n"));
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:video 1 udp 10 203.0.113.1 5000 typ srflx", SdpMid: "video", SdpMLineIndex: 0));

        recorder.Requests.Should().ContainSingle(request => request.Method == HttpMethod.Patch)
            .Which.Body.Should().Be("m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:1\r\na=candidate:video 1 udp 10 203.0.113.1 5000 typ srflx\r\n");
    }

    [Fact]
    public async Task Uses_the_nonzero_mline_index_when_mid_is_missing()
    {
        var sink = new Sink();
        var recorder = new WhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp:
            "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=mid:audio\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:video\r\n"));
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:video 1 udp 10 203.0.113.1 5000 typ srflx", SdpMLineIndex: 1));

        recorder.Requests.Should().ContainSingle(request => request.Method == HttpMethod.Patch)
            .Which.Body.Should().Contain("a=mid:1\r\n");
    }

    [Fact]
    public async Task Does_not_patch_when_the_offer_has_no_media_section()
    {
        var sink = new Sink();
        var recorder = new WhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: "v=0\r\ns=-\r\n"));
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx"));

        recorder.Requests.Select(request => request.Method).Should().Equal(HttpMethod.Post);
    }

    [Fact]
    public async Task Does_not_patch_candidates_when_viewer_ice_is_unconfigured()
    {
        var sink = new Sink();
        var recorder = new WhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx"));

        recorder.Requests.Select(request => request.Method).Should().Equal(HttpMethod.Post);
        session.ViewerHasSrflx.Should().BeFalse();
    }

    [Fact]
    public async Task A_missing_whep_location_drops_and_counts_candidate_forwarding()
    {
        var sink = new Sink();
        var recorder = new NoLocationRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx"));

        recorder.PatchCount.Should().Be(0);
        session.DroppedNoResourceViewerCandidates.Should().Be(1);
    }

    [Fact]
    public async Task A_no_content_patch_is_counted_as_success()
    {
        var sink = new Sink();
        var recorder = new WhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx"));

        recorder.Requests.Should().ContainSingle(request => request.Method == HttpMethod.Patch);
        session.FailedViewerCandidatePatches.Should().Be(0);
    }

    [Fact]
    public async Task Refuses_a_line_break_candidate_before_forwarding_or_camera_fallback()
    {
        var sink = new Sink();
        var recorder = new WhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx\r\na=ice-pwd:injected"));

        recorder.Requests.Select(request => request.Method).Should().Equal(HttpMethod.Post);
        session.DroppedInvalidViewerCandidates.Should().Be(1);
    }

    [Theory]
    [InlineData("candidate:one 1 udp 10 203.0.113.1 5000 typ srflx\r\na=candidate:two 1 udp 9 203.0.113.2 5001 typ host")]
    [InlineData("candidate:one 1 udp 10 203.0.113.1 5000 typ srflx\na=candidate:two 1 udp 9 203.0.113.2 5001 typ host")]
    [InlineData("candidate:one 1 udp 10 203.0.113.1 5000 typ srflx\ra=candidate:two 1 udp 9 203.0.113.2 5001 typ host")]
    public async Task Refuses_a_line_break_candidate_before_camera_fallback(string candidate)
    {
        var sink = new Sink();
        Camera? camera = null;
        await using var session = Session(sink, _ =>
        {
            camera = new Camera(sink);
            return Task.FromResult(CameraWebRtcOpening.Open(camera));
        });
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: candidate));

        camera!.Received.Should().NotContain(signal => signal.Kind == CameraSignalKind.Candidate);
        session.DroppedInvalidViewerCandidates.Should().Be(1);
    }

    [Fact]
    public async Task Forwards_no_more_than_fifty_candidates_per_session()
    {
        var sink = new Sink();
        var recorder = new WhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        for (var index = 0; index < 51; index++)
        {
            await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
                Candidate: $"candidate:{index} 1 udp 10 203.0.113.1 5000 typ srflx"));
        }

        recorder.Requests.Count(request => request.Method == HttpMethod.Patch).Should().Be(50);
        session.DroppedOverLimitViewerCandidates.Should().Be(1);
    }

    [Fact]
    public async Task A_local_suffix_in_related_address_does_not_hide_a_public_candidate()
    {
        var sink = new Sink();
        var recorder = new WhepRecorder();
        await using var session = SessionWithWhep(sink, recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx raddr relay.local rport 0"));

        recorder.Requests.Should().ContainSingle(request => request.Method == HttpMethod.Patch);
    }

    private sealed class RetryWhepRecorder : HttpMessageHandler
    {
        public int PatchCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\n"),
                    Headers = { Location = new Uri("/whep/session", UriKind.Relative) },
                });
            }

            PatchCount++;
            var status = PatchCount == 1 ? HttpStatusCode.BadGateway
                : PatchCount == 3 ? HttpStatusCode.BadRequest : HttpStatusCode.NoContent;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private sealed class PatchPolicyRecorder(HttpStatusCode firstStatus, bool throwNetwork = false) : HttpMessageHandler
    {
        public int PatchCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n"),
                    Headers = { Location = new Uri("/whep/session", UriKind.Relative) },
                });
            }

            PatchCount++;
            if (throwNetwork && PatchCount == 1)
            {
                throw new HttpRequestException("network unavailable");
            }

            return Task.FromResult(new HttpResponseMessage(PatchCount == 1 ? firstStatus : HttpStatusCode.NoContent));
        }
    }

    private sealed class NoLocationRecorder : HttpMessageHandler
    {
        public int PatchCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Patch)
            {
                PatchCount++;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n"),
            });
        }
    }

    private sealed class PatchTimeoutRecorder : HttpMessageHandler
    {
        private readonly TaskCompletionSource _firstAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

        public int PatchCount { get; private set; }
        public int CancelledAttempts { get; private set; }

        public CancellationToken AttemptToken { get; private set; }

        public Task WaitForAttemptAsync(int number) =>
            (number == 1 ? _firstAttempt.Task : _secondAttempt.Task).WaitAsync(Patience);
        public Task WaitForFirstCancellationAsync() => _firstCancelled.Task.WaitAsync(Patience);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\n"),
                    Headers = { Location = new Uri("/whep/session", UriKind.Relative) },
                };
            }

            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            PatchCount++;
            AttemptToken = ct;
            (PatchCount == 1 ? _firstAttempt : _secondAttempt).TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                CancelledAttempts++;
                if (PatchCount == 1)
                {
                    _firstCancelled.TrySetResult();
                }
                throw;
            }

            throw new InvalidOperationException("The PATCH request should be cancelled by its bound.");
        }
    }

    private sealed class RetryDelayClock : FakeTimeProvider
    {
        public TaskCompletionSource RetryDelayScheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromMilliseconds(250))
            {
                RetryDelayScheduled.TrySetResult();
            }

            return timer;
        }
    }

    [Fact]
    public async Task Each_patch_attempt_is_cancelled_at_its_one_second_bound()
    {
        var sink = new Sink();
        var recorder = new PatchTimeoutRecorder();
        var clock = new RetryDelayClock();
        var options = Options.Create(new CameraMediaPlaneOptions
        {
            Enabled = true,
            SignallingAddress = new Uri("http://plane.invalid:8889/"),
            Username = "reeve",
            Password = "plane-password",
        });
        await using var session = new MediaPlaneWebRtcSession("cam",
            new MediaPlaneWhepClient(new HttpClient(recorder), options, NullLogger<MediaPlaneWhepClient>.Instance, clock),
            sink, NullLogger.Instance, _ => Task.FromResult(true),
            _ => Task.FromResult(CameraWebRtcOpening.Refused(CameraEndReason.Unknown, "fallback")),
            new RecordingRecorder(), new FixedClock(Started));
        session.ConfigureViewerIce(true);
        await Offer(session);
        var forwarding = session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx")).AsTask();

        await recorder.WaitForAttemptAsync(1);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        recorder.AttemptToken.IsCancellationRequested.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        recorder.AttemptToken.IsCancellationRequested.Should().BeTrue();
        await recorder.WaitForFirstCancellationAsync();
        await clock.RetryDelayScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMilliseconds(249));
        recorder.PatchCount.Should().Be(1);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await recorder.WaitForAttemptAsync(2);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        recorder.AttemptToken.IsCancellationRequested.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await forwarding.WaitAsync(TimeSpan.FromSeconds(5));

        recorder.PatchCount.Should().Be(2);
        recorder.CancelledAttempts.Should().Be(2);
        session.FailedViewerCandidatePatches.Should().Be(1);
    }

    [Fact]
    public async Task The_camera_it_falls_back_to_answers_into_the_viewers_own_sink()
    {
        var sink = new Sink();
        Camera? opened = null;

        await using var session = Session(sink, _ =>
        {
            opened = new Camera(sink);
            return Task.FromResult(CameraWebRtcOpening.Open(opened));
        });
        await Offer(session);

        opened!.Received.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.Offer);
        sink.Signals.Should().ContainSingle()
            .Which.Sdp.Should().Be("v=0\r\ncamera\r\n");
    }

    [Fact]
    public async Task A_camera_that_throws_on_the_offer_ends_the_viewer_rather_than_the_pump()
    {
        var sink = new Sink();

        await using var session = Session(sink, _ => Task.FromResult(
            CameraWebRtcOpening.Open(new Camera(sink) { ThrowOnSend = new InvalidOperationException("no") })));

        var send = async () => await Offer(session);

        await send.Should().NotThrowAsync();
        sink.Signals.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.End);
    }

    [Fact]
    public async Task A_camera_that_hangs_on_teardown_does_not_hold_the_viewer_forever()
    {
        var sink = new Sink();
        var held = new TaskCompletionSource();
        var camera = new Camera(sink) { HoldDispose = held };

        var session = Session(sink, _ => Task.FromResult(CameraWebRtcOpening.Open(camera)),
            closeDeadline: TimeSpan.FromMilliseconds(50));
        await Offer(session);

        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        camera.Disposals.Should().Be(1);
        held.SetResult();
    }

    [Fact]
    public async Task A_camera_opened_after_disposal_is_disposed_rather_than_stranded()
    {
        var sink = new Sink();
        var opening = new TaskCompletionSource();
        Camera? opened = null;

        var session = Session(sink, async _ =>
        {
            await opening.Task;
            opened = new Camera(sink);
            return CameraWebRtcOpening.Open(opened);
        });

        var offering = Offer(session).AsTask();
        await session.DisposeAsync();
        opening.SetResult();
        await offering;

        opened!.Disposals.Should().Be(1);
        opened.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_offer_opens_no_second_camera_and_is_not_passed_on()
    {
        var sink = new Sink();
        List<Camera> opened = [];

        await using var session = Session(sink, _ =>
        {
            var camera = new Camera(sink);
            opened.Add(camera);
            return Task.FromResult(CameraWebRtcOpening.Open(camera));
        });
        await Offer(session);
        await Offer(session);

        opened.Should().ContainSingle()
            .Which.Received.Should().ContainSingle(signal => signal.Kind == CameraSignalKind.Offer);
    }

    [Fact]
    public async Task A_viewers_answer_is_not_passed_on_to_the_camera_it_fell_back_to()
    {
        var sink = new Sink();
        Camera? opened = null;

        await using var session = Session(sink, _ =>
        {
            opened = new Camera(sink);
            return Task.FromResult(CameraWebRtcOpening.Open(opened));
        });
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Answer, Sdp: "v=0\r\nviewer\r\n"));

        opened!.Received.Should().NotContain(signal => signal.Kind == CameraSignalKind.Answer);
    }

    [Fact]
    public async Task A_camera_is_disposed_once_when_the_viewer_ends_and_the_relay_disposes_too()
    {
        var sink = new Sink();
        Camera? opened = null;

        var session = Session(sink, _ =>
        {
            opened = new Camera(sink);
            return Task.FromResult(CameraWebRtcOpening.Open(opened));
        });
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.HungUp));
        await session.DisposeAsync();

        opened!.Disposals.Should().Be(1);
    }

    [Fact]
    public async Task A_configured_session_records_one_negotiation_with_what_it_learned_when_it_ends()
    {
        var recorder = new RecordingRecorder();
        var session = SessionWithWhep(new Sink(), new PlaneWithSrflx("198.51.100.7"), recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate,
            Candidate: "candidate:one 1 udp 10 203.0.113.1 5000 typ srflx"));
        session.ReceiveViewerOutcome(new ViewerIceOutcome(ViewerIceResult.Connected, ViewerIcePair.Stun, null));

        await session.DisposeAsync();
        await session.DisposeAsync();

        recorder.Records.Should().ContainSingle().Which.Should().Be(new ViewerNegotiationRecord(
            Started, true, true, false, true, ViewerNetwork.Outside,
            ViewerNegotiationResult.Connected, ViewerIcePair.Stun, null));
    }

    [Fact]
    public async Task A_configured_session_that_never_reports_is_recorded_as_unreported()
    {
        var recorder = new RecordingRecorder();
        var session = SessionWithWhep(new Sink(), new PlaneWithSrflx("198.51.100.7"), recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);

        await session.DisposeAsync();

        var record = recorder.Records.Should().ContainSingle().Subject;
        record.Result.Should().Be(ViewerNegotiationResult.Unreported);
        record.Pair.Should().BeNull();
        record.IceConnected.Should().BeNull();
        record.Answered.Should().BeTrue();
    }

    [Fact]
    public async Task A_second_outcome_changes_the_recorded_result_not_at_all()
    {
        var recorder = new RecordingRecorder();
        var session = SessionWithWhep(new Sink(), new PlaneWithSrflx("198.51.100.7"), recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        session.ReceiveViewerOutcome(new ViewerIceOutcome(ViewerIceResult.FellBack, null, false));
        session.ReceiveViewerOutcome(new ViewerIceOutcome(ViewerIceResult.Connected, ViewerIcePair.Lan, null));

        await session.DisposeAsync();

        var record = recorder.Records.Should().ContainSingle().Subject;
        record.Result.Should().Be(ViewerNegotiationResult.FellBack);
        record.IceConnected.Should().BeFalse();
        record.Pair.Should().BeNull();
    }

    [Fact]
    public async Task A_configured_session_the_plane_never_answered_is_recorded_unanswered()
    {
        var recorder = new RecordingRecorder();
        var session = Session(new Sink(), _ => Task.FromResult(CameraWebRtcOpening.Refused(CameraEndReason.Unknown, "no")),
            recorder: recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        session.ReceiveViewerOutcome(new ViewerIceOutcome(ViewerIceResult.NoFallback, null, false));

        await session.DisposeAsync();

        var record = recorder.Records.Should().ContainSingle().Subject;
        record.Answered.Should().BeFalse();
        record.PlaneSrflx.Should().BeFalse();
        record.ViewerNetwork.Should().Be(ViewerNetwork.Unknown);
        record.Result.Should().Be(ViewerNegotiationResult.NoFallback);
    }

    [Fact]
    public async Task An_unconfigured_session_records_nothing()
    {
        var recorder = new RecordingRecorder();
        var session = SessionWithWhep(new Sink(), new PlaneWithSrflx("198.51.100.7"), recorder);
        await Offer(session);
        session.ReceiveViewerOutcome(new ViewerIceOutcome(ViewerIceResult.Connected, ViewerIcePair.Stun, null));

        await session.DisposeAsync();

        recorder.Records.Should().BeEmpty();
    }

    private sealed class PlaneAnswering(string candidateLines) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n" + candidateLines),
                    Headers = { Location = new Uri("/whep/session", UriKind.Relative) },
                }
                : new HttpResponseMessage(HttpStatusCode.NoContent));
    }

    private const string PlaneSrflxV4 = "a=candidate:9 1 udp 10 203.0.113.1 9000 typ srflx\r\n";
    private const string PlaneHostPublicV4 = "a=candidate:8 1 udp 10 93.184.216.34 9000 typ host\r\n";
    private const string PlaneHostPrivateV4 = "a=candidate:7 1 udp 10 10.0.0.5 9000 typ host\r\n";
    private const string ViewerV4SameAsPlane = "candidate:1 1 udp 10 203.0.113.1 5000 typ srflx";
    private const string ViewerV4SameAsPlaneHost = "candidate:4 1 udp 10 93.184.216.34 5000 typ srflx";
    private const string ViewerV4Other = "candidate:2 1 udp 10 198.51.100.7 5000 typ srflx";
    private const string ViewerV6 = "candidate:3 1 udp 10 2606:4700::1111 5000 typ srflx";

    [Theory]
    [InlineData(PlaneSrflxV4, ViewerV4SameAsPlane, ViewerNetwork.Home, true, false)]
    [InlineData(PlaneSrflxV4, ViewerV4SameAsPlane + "|" + ViewerV6, ViewerNetwork.Home, true, false)]
    [InlineData(PlaneSrflxV4, ViewerV4Other + "|" + ViewerV6, ViewerNetwork.Outside, true, false)]
    [InlineData(PlaneSrflxV4, ViewerV6, ViewerNetwork.Unknown, true, false)]
    [InlineData(PlaneHostPublicV4, ViewerV4SameAsPlaneHost, ViewerNetwork.Home, false, true)]
    [InlineData(PlaneHostPublicV4, ViewerV4Other, ViewerNetwork.Outside, false, true)]
    [InlineData(PlaneHostPrivateV4, ViewerV4Other, ViewerNetwork.Unknown, false, false)]
    public async Task The_recorded_network_and_plane_flags_follow_the_addresses_each_side_offered(
        string planeCandidates, string viewerCandidates, ViewerNetwork expected, bool planeSrflx, bool planePublicHost)
    {
        var recorder = new RecordingRecorder();
        var session = SessionWithWhep(new Sink(), new PlaneAnswering(planeCandidates), recorder);
        session.ConfigureViewerIce(true);
        await Offer(session);
        foreach (var candidate in viewerCandidates.Split('|'))
        {
            await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: candidate));
        }

        await session.DisposeAsync();

        var record = recorder.Records.Should().ContainSingle().Subject;
        record.ViewerNetwork.Should().Be(expected);
        record.PlaneSrflx.Should().Be(planeSrflx);
        record.PlanePublicHost.Should().Be(planePublicHost);
        record.ViewerSrflx.Should().BeTrue();
    }
}
