using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneIngestNegotiatorTests
{
    private static readonly Guid Instance = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private const string Offer = "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\n";
    private const string Answer = "v=0\r\no=- 2 2 IN IP4 0.0.0.0\r\ns=-\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\n";

    private sealed class Camera : ICameraWebRtcSessionOpener, ICameraWebRtcSession
    {
        private ICameraSignalSink? sink;

        public List<CameraSignal> Received { get; } = [];

        public bool Disposed { get; private set; }

        public TaskCompletionSource Offered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CameraWebRtcOpening? Refusal { get; set; }

        public Func<Camera, Task>? WhenOffered { get; set; }

        public Func<CancellationToken, Task>? WhenOpening { get; set; }

        public bool StallsOnOffer { get; set; }

        public Task<bool> CanNegotiateAsync(Guid pluginInstanceId, string deviceSourceId, CancellationToken ct) =>
            Task.FromResult(true);

        public async Task<CameraWebRtcOpening> OpenAsync(
            Guid pluginInstanceId,
            string deviceSourceId,
            CameraWebRtcSessionOptions options,
            ICameraSignalSink signalSink,
            CancellationToken cancellationToken)
        {
            sink = signalSink;
            if (WhenOpening is not null)
            {
                await WhenOpening(cancellationToken);
            }

            return Refusal ?? CameraWebRtcOpening.Open(this);
        }

        public async ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
        {
            Received.Add(signal);
            if (signal.Kind != CameraSignalKind.Offer)
            {
                return;
            }

            if (WhenOffered is not null)
            {
                await WhenOffered(this);
            }

            Offered.TrySetResult();
            if (StallsOnOffer)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }

        public ValueTask RaiseAsync(CameraSignal signal) => sink!.RaiseAsync(signal);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static MediaPlaneIngestNegotiator Negotiator(Camera camera, TimeSpan? budget = null) =>
        new(camera,
            Options.Create(new CameraMediaPlaneOptions
            {
                IngestBudget = budget ?? TimeSpan.FromSeconds(5),
                IngestCandidateGrace = TimeSpan.FromMilliseconds(150),
            }),
            NullLogger<MediaPlaneIngestNegotiator>.Instance);

    private static CameraSignal Candidate(string address) =>
        new(CameraSignalKind.Candidate, Candidate: $"candidate:1 1 udp 1 {address} 41000 typ host", SdpMid: "0");

    [Fact]
    public async Task An_offer_the_camera_can_read_reaches_it_unchanged()
    {
        var camera = new Camera { WhenOffered = c => c.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Answer)).AsTask() };

        await Negotiator(camera).NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);

        camera.Received.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new CameraSignal(CameraSignalKind.Offer, Offer));
    }

    [Fact]
    public async Task A_codec_the_camera_cannot_parse_is_taken_out_before_the_offer_goes()
    {
        const string wide = "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\n"
            + "m=audio 9 UDP/TLS/RTP/SAVPF 112 111\r\na=mid:0\r\n"
            + "a=rtpmap:112 multiopus/48000/3\r\na=rtpmap:111 opus/48000/2\r\n";
        var camera = new Camera { WhenOffered = c => c.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Answer)).AsTask() };

        await Negotiator(camera).NegotiateAsync(Instance, "front-door", wide, CancellationToken.None);

        camera.Received.Should().ContainSingle().Which.Sdp.Should().NotContain("multiopus");
    }

    [Fact]
    public async Task The_cameras_candidates_come_back_inside_its_answer()
    {
        var camera = new Camera
        {
            WhenOffered = async c =>
            {
                await c.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Answer));
                await c.RaiseAsync(Candidate("192.0.2.7"));
                await c.RaiseAsync(Candidate("192.0.2.8"));
                await c.RaiseAsync(new CameraSignal(CameraSignalKind.Candidate));
            },
        };

        var result = await Negotiator(camera).NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);

        result.AnswerSdp.Should().Contain("192.0.2.7").And.Contain("192.0.2.8");
    }

    [Fact]
    public async Task Candidates_that_arrive_before_the_answer_are_not_lost()
    {
        var camera = new Camera
        {
            WhenOffered = async c =>
            {
                await c.RaiseAsync(Candidate("192.0.2.7"));
                await c.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Answer));
                await c.RaiseAsync(new CameraSignal(CameraSignalKind.Candidate));
            },
        };

        var result = await Negotiator(camera).NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);

        result.AnswerSdp.Should().Contain("192.0.2.7");
    }

    [Fact]
    public async Task A_camera_that_never_says_it_has_finished_is_answered_anyway()
    {
        var camera = new Camera
        {
            WhenOffered = async c =>
            {
                await c.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Answer));
                await c.RaiseAsync(Candidate("192.0.2.7"));
            },
        };

        var result = await Negotiator(camera).NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);

        result.AnswerSdp.Should().Contain("192.0.2.7");
        result.Session.Should().BeSameAs(camera);
    }

    [Fact]
    public async Task A_negotiated_session_is_handed_back_open()
    {
        var camera = new Camera { WhenOffered = c => c.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Answer)).AsTask() };

        var result = await Negotiator(camera).NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);

        result.Session.Should().NotBeNull();
        camera.Disposed.Should().BeFalse();
    }

    [Fact]
    public async Task A_camera_that_never_answers_costs_a_session_and_not_a_leak()
    {
        var camera = new Camera { WhenOffered = _ => Task.CompletedTask };

        var result = await Negotiator(camera, TimeSpan.FromMilliseconds(300))
            .NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);

        result.AnswerSdp.Should().BeNull();
        result.Session.Should().BeNull();
        camera.Disposed.Should().BeTrue("an encoder left running on the device is what a leak looks like here");
    }

    private static async Task<MediaPlaneIngestNegotiation> NegotiateWithCameraAnsweringAfter(
        TimeSpan? answersAfter, CameraMediaPlaneOptions options, Camera camera)
    {
        var time = new CountingTime();
        var negotiation = new MediaPlaneIngestNegotiator(
                camera, Options.Create(options), NullLogger<MediaPlaneIngestNegotiator>.Instance, time)
            .NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);
        await camera.Offered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        if (answersAfter is { } due)
        {
            time.Advance(due);
            var timersBeforeGrace = time.Timers;
            await camera.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Answer));
            await Spin.UntilAsync(() => negotiation.IsCompleted || time.Timers > timersBeforeGrace);
        }

        if (!negotiation.IsCompleted)
        {
            time.Advance(TimeSpan.FromMinutes(1));
        }

        return await negotiation.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_camera_that_answers_ten_seconds_after_the_offer_is_negotiated_with_default_options()
    {
        var camera = new Camera { WhenOffered = _ => Task.CompletedTask };

        var result = await NegotiateWithCameraAnsweringAfter(
            TimeSpan.FromSeconds(10), new CameraMediaPlaneOptions(), camera);

        result.AnswerSdp.Should().NotBeNull();
        result.Session.Should().BeSameAs(camera);
        camera.Disposed.Should().BeFalse();
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(16, true)]
    public async Task The_configured_plane_timeout_decides_whether_a_ten_second_camera_is_served(
        int planeReadSeconds, bool served)
    {
        var camera = new Camera { WhenOffered = _ => Task.CompletedTask };
        var options = new CameraMediaPlaneOptions { PlaneReadTimeout = TimeSpan.FromSeconds(planeReadSeconds) };

        var result = await NegotiateWithCameraAnsweringAfter(TimeSpan.FromSeconds(10), options, camera);

        (result.AnswerSdp is not null).Should().Be(served);
        camera.Disposed.Should().Be(!served);
    }

    [Fact]
    public async Task A_camera_that_never_answers_ends_in_a_timeout_under_default_options_and_is_abandoned()
    {
        var camera = new Camera { WhenOffered = _ => Task.CompletedTask };

        var result = await NegotiateWithCameraAnsweringAfter(null, new CameraMediaPlaneOptions(), camera);

        result.AnswerSdp.Should().BeNull();
        result.Session.Should().BeNull();
        result.Reason.Should().Be(CameraEndReason.Timeout);
        camera.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_camera_that_ends_the_negotiation_is_reported_with_its_own_reason()
    {
        var camera = new Camera
        {
            WhenOffered = c => c.RaiseAsync(
                new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.Busy)).AsTask(),
        };

        var result = await Negotiator(camera).NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);

        result.AnswerSdp.Should().BeNull();
        result.Reason.Should().Be(CameraEndReason.Busy);
        camera.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_refusal_to_open_is_passed_on_rather_than_dressed_as_a_timeout()
    {
        var camera = new Camera
        {
            Refusal = CameraWebRtcOpening.Refused(CameraEndReason.OutOfResources, "the encoder is in use"),
        };

        var result = await Negotiator(camera).NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);

        result.Session.Should().BeNull();
        result.Reason.Should().Be(CameraEndReason.OutOfResources);
    }

    [Fact]
    public async Task A_device_with_no_webrtc_at_all_is_not_an_error_worth_retrying()
    {
        var camera = new Camera { Refusal = CameraWebRtcOpening.NotSupported };

        var result = await Negotiator(camera).NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);

        result.Session.Should().BeNull();
        result.Reason.Should().Be(CameraEndReason.Unsupported);
    }

    [Fact]
    public async Task A_camera_too_slow_to_open_is_refused_rather_than_thrown_at_the_plane()
    {
        var camera = new Camera { WhenOpening = ct => Task.Delay(Timeout.Infinite, ct) };

        var result = await Negotiator(camera, TimeSpan.FromMilliseconds(200))
            .NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        result.Session.Should().BeNull();
        result.AnswerSdp.Should().BeNull();
        result.Reason.Should().Be(CameraEndReason.Timeout);
    }

    [Fact]
    public async Task A_plane_that_walks_away_mid_negotiation_takes_the_cameras_encoder_with_it()
    {
        using var planeLeft = new CancellationTokenSource();
        var camera = new Camera
        {
            StallsOnOffer = true,
            WhenOffered = _ => { planeLeft.Cancel(); return Task.CompletedTask; },
        };

        var negotiating = Negotiator(camera).NegotiateAsync(Instance, "front-door", Offer, planeLeft.Token);

        await negotiating.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        camera.Disposed.Should().BeTrue("nothing else on this path will ever end that session");
    }

    [Fact]
    public async Task A_plugin_that_throws_after_the_open_still_costs_the_camera_its_encoder()
    {
        var camera = new Camera { WhenOffered = _ => throw new InvalidOperationException("the gateway went away") };

        var result = await Negotiator(camera).NegotiateAsync(Instance, "front-door", Offer, CancellationToken.None);

        result.Session.Should().BeNull();
        result.Reason.Should().Be(CameraEndReason.Timeout);
        camera.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_plane_that_walks_away_while_the_camera_is_silent_still_frees_it()
    {
        using var planeLeft = new CancellationTokenSource();
        var camera = new Camera { WhenOffered = _ => { planeLeft.Cancel(); return Task.CompletedTask; } };

        var result = await Negotiator(camera)
            .NegotiateAsync(Instance, "front-door", Offer, planeLeft.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        result.Session.Should().BeNull();
        camera.Disposed.Should().BeTrue();
    }
}
