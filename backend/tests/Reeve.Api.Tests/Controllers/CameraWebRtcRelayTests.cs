using System.Collections.Concurrent;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Api.Controllers;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public class CameraWebRtcRelayTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private sealed class SignallingClock : FakeTimeProvider
    {
        public static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

        private readonly ConcurrentDictionary<TimeSpan, TaskCompletionSource> armed = new();

        public Task TimerWithDue(TimeSpan due) => Armed(due).Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Armed(dueTime).TrySetResult();
            return timer;
        }

        private TaskCompletionSource Armed(TimeSpan due) =>
            armed.GetOrAdd(due, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private sealed class FakeTransport : ICameraSignalTransport
    {
        private readonly Channel<string> _fromViewer = Channel.CreateUnbounded<string>();
        private readonly Channel<string> _toViewer = Channel.CreateUnbounded<string>();
        private readonly bool _blockAfterHandshake;
        private int _sendCount;

        public FakeTransport(bool blockAfterHandshake = false) => _blockAfterHandshake = blockAfterHandshake;

        public void FromViewer(string message) => _fromViewer.Writer.TryWrite(message);

        public void ViewerLeaves() => _fromViewer.Writer.TryComplete();

        public async Task<string> NextSentAsync()
        {
            using var deadline = new CancellationTokenSource(Patience);
            return await _toViewer.Reader.ReadAsync(deadline.Token);
        }

        public ValueTask SendAsync(string message, CancellationToken cancellationToken)
        {
            var sendNumber = Interlocked.Increment(ref _sendCount);
            if (_blockAfterHandshake && sendNumber > 1)
            {
                return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
            }

            _toViewer.Writer.TryWrite(message);
            return ValueTask.CompletedTask;
        }

        public async ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await _fromViewer.Reader.ReadAsync(cancellationToken);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }
    }

    private sealed class FakeSession : ICameraWebRtcSession, IMediaPlaneViewerSession
    {
        public List<CameraSignal> Received { get; } = [];

        public bool Disposed { get; private set; }

        public ViewerNetwork ViewerNetwork => ViewerNetwork.Unknown;
        public bool Answered => false;
        public ViewerIceOutcome? Outcome => Outcomes.FirstOrDefault();
        public bool ViewerHasSrflx => false;
        public bool PlaneHasSrflx => false;
        public bool PlaneHasPublicHost => false;
        public int DroppedInvalidViewerCandidates => 0;
        public int DroppedNoResourceViewerCandidates => 0;
        public int DroppedOverLimitViewerCandidates => 0;
        public int FailedViewerCandidatePatches => 0;

        public List<ViewerIceOutcome> Outcomes { get; } = [];

        public void ConfigureViewerIce(bool configured) { }

        public void ReceiveViewerOutcome(ViewerIceOutcome outcome) => Outcomes.Add(outcome);

        public ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken)
        {
            Received.Add(signal);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DirectFakeSession : ICameraWebRtcSession
    {
        public List<CameraSignal> Received { get; } = [];
        public ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken) { Received.Add(signal); return ValueTask.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed record Rig(
        CameraWebRtcRelay Relay, FakeTransport Transport, FakeSession Session, List<string> SlotEvents)
    {
        public Task RunAsync() => Relay.RunAsync(
            Session,
            Transport,
            new CameraViewerSlot(
                () => { SlotEvents.Add("renew"); return Task.FromResult(CameraSlotRenewalResult.Renewed); },
                () => Record("release"),
                TimeSpan.FromMinutes(5), TimeProvider.System),
            CancellationToken.None);

        private Task Record(string what)
        {
            SlotEvents.Add(what);
            return Task.CompletedTask;
        }
    }

    private static Rig ARig() =>
        new(new CameraWebRtcRelay(NullLogger.Instance), new FakeTransport(), new FakeSession(), []);

    [Fact]
    public async Task Announces_the_ice_servers_before_anything_else()
    {
        var rig = ARig();
        var run = rig.RunAsync();

        (await rig.Transport.NextSentAsync()).Should().Contain("ice-servers");

        rig.Transport.ViewerLeaves();
        await run.WaitAsync(Patience);
    }

    [Fact]
    public async Task Sends_an_end_reason_and_releases_the_slot_when_renewal_is_refused()
    {
        var relay = new CameraWebRtcRelay(NullLogger.Instance);
        var transport = new FakeTransport();
        var session = new FakeSession();
        var released = false;
        var run = relay.RunAsync(
            session,
            transport,
            new CameraViewerSlot(
                () => Task.FromResult(CameraSlotRenewalResult.Refused),
                () => { released = true; return Task.CompletedTask; },
                TimeSpan.FromMilliseconds(10), TimeProvider.System),
            CancellationToken.None);

        (await transport.NextSentAsync()).Should().Contain("ice-servers");
        var end = await transport.NextSentAsync();
        end.Should().Contain("\"end\"").And.Contain("viewer limit");

        await run.WaitAsync(Patience);
        session.Disposed.Should().BeTrue();
        released.Should().BeTrue();
    }

    [Fact]
    public async Task Tears_down_when_refusal_end_cannot_be_sent_from_a_full_queue()
    {
        var clock = new SignallingClock();
        var relay = new CameraWebRtcRelay(NullLogger.Instance, timeProvider: clock);
        var transport = new FakeTransport(blockAfterHandshake: true);
        var session = new FakeSession();
        var released = false;
        for (var queued = 0; queued < 256; queued++)
        {
            await relay.RaiseAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "queued"));
        }

        var run = relay.RunAsync(
            session,
            transport,
            new CameraViewerSlot(
                () => Task.FromResult(CameraSlotRenewalResult.Refused),
                () => { released = true; return Task.CompletedTask; },
                TimeSpan.FromMilliseconds(10), clock),
            CancellationToken.None);

        (await transport.NextSentAsync()).Should().Contain("ice-servers");
        await clock.TimerWithDue(TimeSpan.FromMilliseconds(10)).WaitAsync(Patience);
        clock.Advance(TimeSpan.FromMilliseconds(10));
        await clock.TimerWithDue(TimeSpan.FromSeconds(2)).WaitAsync(Patience);
        clock.Advance(TimeSpan.FromSeconds(2));
        await run.WaitAsync(Patience);
        session.Disposed.Should().BeTrue();
        released.Should().BeTrue();
    }

    [Fact]
    public async Task Carries_the_viewers_offer_to_the_camera()
    {
        var rig = ARig();
        rig.Transport.FromViewer("""{"type":"offer","sdp":"v=0 marker"}""");
        rig.Transport.ViewerLeaves();

        await rig.RunAsync();

        rig.Session.Received.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Kind = CameraSignalKind.Offer, Sdp = "v=0 marker" });
    }

    [Fact]
    public async Task A_configured_outcome_is_consumed_by_the_plane_session()
    {
        var rig = ARig();
        rig.Transport.FromViewer("""{"type":"outcome","result":"connected","pair":"stun"}""");
        rig.Transport.ViewerLeaves();

        await rig.Relay.RunAsync(rig.Session, rig.Transport,
            new CameraViewerSlot(() => Task.FromResult(CameraSlotRenewalResult.Renewed), () => Task.CompletedTask,
                TimeSpan.FromMinutes(5), TimeProvider.System), CancellationToken.None,
            new ViewerIceServers([new RTCIceServer(["stun:stun.example.test:3478"])], "all"));

        rig.Session.Outcomes.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new
            {
                Result = ViewerIceResult.Connected,
                Pair = (ViewerIcePair?)ViewerIcePair.Stun,
                IceConnected = (bool?)null,
            });
        rig.Session.Received.Should().BeEmpty();
    }

    private static readonly ViewerIceServers ConfiguredServers =
        new([new RTCIceServer(["stun:stun.example.test:3478"])], "all");

    private static (CameraWebRtcRelay Relay, Task Run) StartWithGrace(
        Rig rig, SignallingClock clock, ViewerIceServers? servers)
    {
        var relay = new CameraWebRtcRelay(NullLogger.Instance, outcomeGrace: SignallingClock.Grace, timeProvider: clock);
        var run = relay.RunAsync(rig.Session, rig.Transport,
            new CameraViewerSlot(() => Task.FromResult(CameraSlotRenewalResult.Renewed), () => Task.CompletedTask,
                TimeSpan.FromMinutes(5), TimeProvider.System), CancellationToken.None, servers);
        return (relay, run);
    }

    [Fact]
    public async Task A_host_end_does_not_stop_the_reader_before_the_viewer_reports_its_outcome()
    {
        var rig = ARig();
        var clock = new SignallingClock();
        var (relay, run) = StartWithGrace(rig, clock, ConfiguredServers);

        (await rig.Transport.NextSentAsync()).Should().Contain("ice-servers");
        await relay.RaiseAsync(new CameraSignal(CameraSignalKind.End, Reason: "no answer"));
        (await rig.Transport.NextSentAsync()).Should().Contain("\"end\"");
        await clock.TimerWithDue(SignallingClock.Grace).WaitAsync(Patience);
        rig.Transport.FromViewer("""{"type":"outcome","result":"no-fallback","iceConnected":false}""");
        await run.WaitAsync(Patience);

        rig.Session.Outcomes.Should().ContainSingle()
            .Which.Result.Should().Be(ViewerIceResult.NoFallback);
    }

    [Fact]
    public async Task A_configured_host_end_tears_down_when_the_viewer_never_answers()
    {
        var rig = ARig();
        var clock = new SignallingClock();
        var (relay, run) = StartWithGrace(rig, clock, ConfiguredServers);

        (await rig.Transport.NextSentAsync()).Should().Contain("ice-servers");
        await relay.RaiseAsync(new CameraSignal(CameraSignalKind.End, Reason: "no answer"));
        (await rig.Transport.NextSentAsync()).Should().Contain("\"end\"");
        await clock.TimerWithDue(SignallingClock.Grace).WaitAsync(Patience);
        run.IsCompleted.Should().BeFalse();
        clock.Advance(SignallingClock.Grace);
        await run.WaitAsync(Patience);

        rig.Session.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task An_unconfigured_host_end_tears_down_without_waiting_for_an_outcome()
    {
        var rig = ARig();
        var clock = new SignallingClock();
        var (relay, run) = StartWithGrace(rig, clock, null);

        (await rig.Transport.NextSentAsync()).Should().Contain("ice-servers");
        await relay.RaiseAsync(new CameraSignal(CameraSignalKind.End, Reason: "no encoder free"));
        (await rig.Transport.NextSentAsync()).Should().Contain("\"end\"");
        await run.WaitAsync(Patience);

        clock.TimerWithDue(SignallingClock.Grace).IsCompleted.Should().BeFalse();
        rig.Session.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task An_unconfigured_outcome_is_ignored_and_never_becomes_a_camera_signal()
    {
        var rig = ARig();
        rig.Transport.FromViewer("""{"type":"outcome","result":"connected","pair":"stun"}""");
        rig.Transport.ViewerLeaves();

        await rig.RunAsync();

        rig.Session.Outcomes.Should().BeEmpty();
        rig.Session.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_direct_camera_never_receives_an_outcome_even_if_the_relay_is_given_servers()
    {
        var relay = new CameraWebRtcRelay(NullLogger.Instance);
        var transport = new FakeTransport();
        var camera = new DirectFakeSession();
        transport.FromViewer("""{"type":"outcome","result":"connected","pair":"stun"}""");
        transport.ViewerLeaves();

        await relay.RunAsync(camera, transport,
            new CameraViewerSlot(() => Task.FromResult(CameraSlotRenewalResult.Renewed), () => Task.CompletedTask,
                TimeSpan.FromMinutes(5), TimeProvider.System), CancellationToken.None,
            new ViewerIceServers([new RTCIceServer(["stun:stun.example.test:3478"])], "all"));

        camera.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Carries_the_cameras_answer_to_the_viewer()
    {
        var rig = ARig();
        var run = rig.RunAsync();
        await rig.Transport.NextSentAsync();

        await rig.Relay.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Sdp: "v=0 marker"), default);

        (await rig.Transport.NextSentAsync()).Should().Contain("\"answer\"").And.Contain("v=0 marker");
        rig.Transport.ViewerLeaves();
        await run.WaitAsync(Patience);
    }

    [Fact]
    public async Task Drops_a_message_it_cannot_read_and_keeps_going()
    {
        var rig = ARig();
        rig.Transport.FromViewer("not json at all");
        rig.Transport.FromViewer("""{"type":"offer","sdp":"v=0 marker"}""");
        rig.Transport.ViewerLeaves();

        await rig.RunAsync();

        rig.Session.Received.Should().ContainSingle().Which.Kind.Should().Be(CameraSignalKind.Offer);
    }

    [Fact]
    public async Task Ends_the_session_when_the_viewer_leaves()
    {
        var rig = ARig();
        rig.Transport.ViewerLeaves();

        await rig.RunAsync();

        rig.Session.Disposed.Should().BeTrue();
        rig.SlotEvents.Should().Contain("release");
    }

    [Fact]
    public async Task Ends_when_the_camera_hangs_up_and_says_so_first()
    {
        var rig = ARig();
        var run = rig.RunAsync();
        await rig.Transport.NextSentAsync();

        await rig.Relay.RaiseAsync(new CameraSignal(CameraSignalKind.End, Reason: "no encoder free"), default);

        (await rig.Transport.NextSentAsync()).Should().Contain("\"end\"").And.Contain("no encoder free");
        await run.WaitAsync(Patience);
        rig.Session.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Gives_the_viewer_slot_back_when_the_camera_refuses_to_close()
    {
        var events = new List<string>();
        var transport = new FakeTransport();
        transport.ViewerLeaves();

        await new CameraWebRtcRelay(NullLogger.Instance).RunAsync(
            new StubbornSession(),
            transport,
            new CameraViewerSlot(
                () => Task.FromResult(CameraSlotRenewalResult.Renewed),
                () => { events.Add("release"); return Task.CompletedTask; },
                TimeSpan.FromMinutes(5), TimeProvider.System),
            CancellationToken.None);

        events.Should().Contain("release");
    }

    [Fact]
    public async Task Stops_queueing_for_a_camera_that_signals_after_the_negotiation_is_over()
    {
        var rig = ARig();
        rig.Transport.ViewerLeaves();
        await rig.RunAsync();

        var flushing = Task.Run(async () =>
        {
            for (var written = 0; written < 512; written++)
            {
                await rig.Relay.RaiseAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "c"), default);
            }
        });

        await flushing.WaitAsync(Patience);
    }

    [Fact]
    public async Task Finishes_both_directions_when_one_of_them_fails()
    {
        var transport = new HalfBrokenTransport();
        var session = new FakeSession();
        var relay = new CameraWebRtcRelay(NullLogger.Instance);
        await relay.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Sdp: "v=0 marker"), default);

        var run = relay.RunAsync(
            session, transport, ASlot(new List<string>()), CancellationToken.None);
        var sendFinishedWhenTheRunEnded = run.ContinueWith(
            _ => transport.SendFinished, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        await transport.Receiving.Task.WaitAsync(Patience);
        run.IsCompleted.Should().BeFalse("the camera direction is still writing");

        transport.LetTheSendFinish.SetResult();
        await FluentActions.Awaiting(() => run.WaitAsync(Patience)).Should().ThrowAsync<IOException>();
        (await sendFinishedWhenTheRunEnded).Should().BeTrue("the run ends only once the camera direction has finished");
    }

    [Fact]
    public async Task Keeps_renewing_after_a_renewal_fails()
    {
        var attempts = 0;
        var attempted = new SemaphoreSlim(0);
        var clock = new SignallingClock();
        var transport = new FakeTransport();
        var run = new CameraWebRtcRelay(NullLogger.Instance).RunAsync(
            new FakeSession(),
            transport,
            new CameraViewerSlot(
                () => { attempts++; attempted.Release(); return Task.FromResult(CameraSlotRenewalResult.Unavailable); },
                () => Task.CompletedTask,
                TimeSpan.FromMilliseconds(20), clock),
            CancellationToken.None);

        await clock.TimerWithDue(TimeSpan.FromMilliseconds(20)).WaitAsync(Patience);
        for (var renewal = 0; renewal < 2; renewal++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            (await attempted.WaitAsync(Patience)).Should().BeTrue("each renewal period tries again");
        }

        transport.ViewerLeaves();
        await run.WaitAsync(Patience);

        attempts.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task Keeps_an_idle_socket_alive()
    {
        var rig = ARig() with { Relay = new CameraWebRtcRelay(NullLogger.Instance, TimeSpan.FromMilliseconds(20)) };
        var run = rig.RunAsync();

        (await rig.Transport.NextSentAsync()).Should().Contain("ice-servers");
        (await rig.Transport.NextSentAsync()).Should().Contain("keepalive");

        rig.Transport.ViewerLeaves();
        await run.WaitAsync(Patience);
    }

    [Fact]
    public async Task Gives_the_viewer_slot_back_even_when_the_socket_fails()
    {
        var session = new FakeSession();
        var events = new List<string>();

        await FluentActions.Awaiting(() => new CameraWebRtcRelay(NullLogger.Instance).RunAsync(
                session,
                new ExplodingTransport(),
                new CameraViewerSlot(
                    () => Task.FromResult(CameraSlotRenewalResult.Renewed),
                    () => { events.Add("release"); return Task.CompletedTask; },
                    TimeSpan.FromMinutes(5), TimeProvider.System),
                CancellationToken.None))
            .Should().ThrowAsync<IOException>();

        events.Should().Contain("release");
        session.Disposed.Should().BeTrue();
    }

    private static CameraViewerSlot ASlot(List<string> events) => new(
        () => Task.FromResult(CameraSlotRenewalResult.Renewed),
        () => { events.Add("release"); return Task.CompletedTask; },
        TimeSpan.FromMinutes(5), TimeProvider.System);

    private sealed class StubbornSession : ICameraWebRtcSession
    {
        public ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => throw new IOException("the workload is gone");
    }

    private sealed class HalfBrokenTransport : ICameraSignalTransport
    {
        public TaskCompletionSource Receiving { get; } = new();

        public TaskCompletionSource LetTheSendFinish { get; } = new();

        public bool SendFinished { get; private set; }

        private int sends;

        public async ValueTask SendAsync(string message, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref sends) == 1)
            {
                return;
            }

            await LetTheSendFinish.Task;
            SendFinished = true;
        }

        public ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            Receiving.TrySetResult();
            throw new IOException("the viewer's connection was reset");
        }
    }

    private sealed class ExplodingTransport : ICameraSignalTransport
    {
        public ValueTask SendAsync(string message, CancellationToken cancellationToken) =>
            throw new IOException("the socket went away");

        public ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(null);
    }
}
