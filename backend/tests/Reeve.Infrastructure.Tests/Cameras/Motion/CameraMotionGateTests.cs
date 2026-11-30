using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.Motion;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class CameraMotionGateTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Camera = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private sealed class StoreDouble(ManualTimeProvider clock) : IMotionStretchStore
    {
        private readonly Dictionary<Guid, (MotionStretchRecord Record, DateTimeOffset Expires)> running = [];

        public PtzQuietWindow? Window { get; set; }

        public List<(Guid StretchId, DateTimeOffset End)> DueExtensions { get; } = [];

        public List<DateTimeOffset> Touches { get; } = [];

        public string? FailAt { get; set; }

        private void FailIf(string operation)
        {
            if (FailAt == operation)
            {
                throw new InvalidOperationException($"{operation} failed");
            }
        }

        public Task<PtzQuietWindow?> GetPtzWindowAsync(Guid cameraId, CancellationToken cancellationToken)
        {
            FailIf("ptz");
            return Task.FromResult(Window);
        }

        public Task<MotionStretchRecord?> StartOrExtendAsync(Guid cameraId, MotionStretchRecord candidate, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FailIf("run");
            if (running.TryGetValue(cameraId, out var held) && held.Expires > clock.UtcNow)
            {
                running[cameraId] = (held.Record, clock.UtcNow + CameraMotionReporting.Hold);
                Touches.Add(clock.UtcNow);
                return Task.FromResult<MotionStretchRecord?>(held.Record);
            }

            running[cameraId] = (candidate, clock.UtcNow + CameraMotionReporting.Hold);
            Touches.Add(clock.UtcNow);
            FailIf("run-after-write");
            return Task.FromResult<MotionStretchRecord?>(null);
        }

        public Task ExtendDueAsync(Guid cameraId, Guid stretchId, DateTimeOffset expectedEnd, CancellationToken cancellationToken)
        {
            FailIf("due");
            DueExtensions.Add((stretchId, expectedEnd));
            return Task.CompletedTask;
        }

        public Task RecordPtzSignalAsync(Guid cameraId, DateTimeOffset signalAt, DateTimeOffset quietUntil, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class OpenerDouble : IMotionStretchOpener
    {
        public List<(Guid CameraId, Guid StretchId, DateTimeOffset Onset, DateTimeOffset Arrival)> Opened { get; } = [];

        public List<CancellationToken> Tokens { get; } = [];

        public bool Throws { get; set; }

        public bool ThrowsAfterAnnouncing { get; set; }

        public Task OpenAsync(Guid cameraId, Guid stretchId, DateTimeOffset onset, DateTimeOffset arrival, CancellationToken cancellationToken)
        {
            Opened.Add((cameraId, stretchId, onset, arrival));
            Tokens.Add(cancellationToken);
            if (ThrowsAfterAnnouncing)
            {
                throw new MotionStartAnnouncedException(new InvalidOperationException("push failed"));
            }

            return Throws ? throw new InvalidOperationException("open failed") : Task.CompletedTask;
        }
    }

    private sealed class LifetimeDouble : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => stopping.Cancel();
    }

    private sealed class CapturingLogger : ILogger<CameraMotionGate>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings++;
            }
        }
    }

    private sealed class Fixture
    {
        public ManualTimeProvider Clock { get; } = new(Start);

        public StoreDouble Store { get; }

        public OpenerDouble Opener { get; } = new();

        public LifetimeDouble Lifetime { get; } = new();

        public CapturingLogger Log { get; } = new();

        public CameraMotionGate Gate { get; }

        public Fixture()
        {
            Store = new StoreDouble(Clock);
            Gate = new CameraMotionGate(Store, Opener, Clock, Lifetime, Log);
        }

        public Task Heartbeat(DateTimeOffset? observed = null, string? deviceType = DeviceTypes.Camera) =>
            Gate.OnHeartbeatAsync(Camera, deviceType, observed, CancellationToken.None);

        public async Task HeartbeatsEvery(TimeSpan interval, int count, TimeSpan? lag = null)
        {
            for (var i = 0; i < count; i++)
            {
                await Heartbeat(lag is { } behind ? Clock.UtcNow - behind : null);
                Clock.UtcNow += interval;
            }
        }
    }

    [Fact]
    public async Task The_first_heartbeat_starts_a_counted_stretch_and_hands_it_to_the_opener_once()
    {
        var f = new Fixture();

        await f.Heartbeat(Start.AddSeconds(-1));

        var opened = f.Opener.Opened.Should().ContainSingle().Subject;
        opened.CameraId.Should().Be(Camera);
        opened.Onset.Should().Be(Start.AddSeconds(-1), "the onset is when the source saw it");
        opened.Arrival.Should().Be(Start);
        f.Store.DueExtensions.Should().BeEmpty("the opener records the index entry of a stretch it opens");
    }

    [Fact]
    public async Task Heartbeats_every_two_seconds_stay_one_stretch_and_move_its_expected_end()
    {
        var f = new Fixture();

        await f.HeartbeatsEvery(CameraMotionReporting.RepeatEvery, 10);

        f.Opener.Opened.Should().ContainSingle();
        f.Store.DueExtensions.Should().HaveCount(9);
        f.Store.DueExtensions.Select(e => e.StretchId).Distinct().Should().ContainSingle()
            .Which.Should().Be(f.Opener.Opened[0].StretchId);
        f.Store.DueExtensions.Last().End.Should().Be(Start.AddSeconds(18) + CameraMotionReporting.Hold);
    }

    [Fact]
    public async Task A_stretch_ends_only_when_the_hold_lapses_and_the_next_heartbeat_opens_a_new_one()
    {
        var f = new Fixture();
        await f.Heartbeat();

        f.Clock.UtcNow = Start + CameraMotionReporting.Hold - TimeSpan.FromMilliseconds(1);
        await f.Heartbeat();
        f.Opener.Opened.Should().ContainSingle("just inside the hold is still the same stretch");

        f.Clock.UtcNow += CameraMotionReporting.Hold + TimeSpan.FromMilliseconds(1);
        await f.Heartbeat();

        f.Opener.Opened.Should().HaveCount(2);
        f.Opener.Opened[1].StretchId.Should().NotBe(f.Opener.Opened[0].StretchId);
    }

    [Fact]
    public async Task A_heartbeat_five_seconds_behind_its_arrival_keeps_a_stretch_of_two_second_heartbeats_in_one_piece()
    {
        var f = new Fixture();

        await f.HeartbeatsEvery(CameraMotionReporting.RepeatEvery, 12, lag: TimeSpan.FromSeconds(5));

        f.Opener.Opened.Should().ContainSingle("the hold runs from arrival, so a source whose clock lags does not split the stretch");
        f.Opener.Opened[0].Onset.Should().Be(Start.AddSeconds(-5));
    }

    [Fact]
    public async Task The_expected_end_of_a_lagging_stretch_runs_from_arrival_not_from_the_reported_time()
    {
        var f = new Fixture();
        await f.Heartbeat(Start.AddSeconds(-5));
        f.Clock.UtcNow += CameraMotionReporting.RepeatEvery;

        await f.Heartbeat(f.Clock.UtcNow - TimeSpan.FromSeconds(5));

        f.Store.DueExtensions.Should().ContainSingle().Which.End.Should().Be(
            Start + CameraMotionReporting.RepeatEvery + CameraMotionReporting.Hold);
    }

    [Fact]
    public async Task A_second_source_on_the_same_camera_extends_the_same_stretch()
    {
        var f = new Fixture();
        await f.Heartbeat();
        f.Clock.UtcNow += TimeSpan.FromSeconds(1);
        await f.Heartbeat();
        f.Clock.UtcNow += TimeSpan.FromSeconds(1);
        await f.Heartbeat();

        f.Opener.Opened.Should().ContainSingle();
        f.Store.DueExtensions.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_stretch_that_starts_inside_the_ptz_window_is_masked_until_it_lapses()
    {
        var f = new Fixture();
        f.Store.Window = new PtzQuietWindow(Start.AddSeconds(-1), Start.AddSeconds(3));

        await f.HeartbeatsEvery(CameraMotionReporting.RepeatEvery, 6);

        f.Opener.Opened.Should().BeEmpty();
        f.Store.DueExtensions.Should().BeEmpty("a masked stretch has no index entry");

        f.Clock.UtcNow += CameraMotionReporting.Hold + TimeSpan.FromSeconds(1);
        await f.Heartbeat();
        f.Opener.Opened.Should().ContainSingle("once the masked stretch lapsed, the next one is counted");
    }

    [Fact]
    public async Task A_counted_stretch_keeps_counting_when_a_ptz_window_opens_over_it()
    {
        var f = new Fixture();
        await f.Heartbeat();
        f.Clock.UtcNow += TimeSpan.FromSeconds(2);
        f.Store.Window = new PtzQuietWindow(Start.AddSeconds(1), Start.AddSeconds(11));

        await f.Heartbeat();

        f.Opener.Opened.Should().ContainSingle();
        f.Store.DueExtensions.Should().ContainSingle("the counted stretch is still extended");
    }

    [Fact]
    public async Task An_onset_observed_before_the_window_opened_counts_though_it_arrives_inside_it()
    {
        var f = new Fixture();
        f.Store.Window = new PtzQuietWindow(Start.AddSeconds(-1), Start.AddSeconds(9));

        await f.Heartbeat(Start.AddSeconds(-3));

        f.Opener.Opened.Should().ContainSingle();
    }

    [Fact]
    public async Task A_future_dated_heartbeat_has_the_time_of_its_arrival_as_its_onset()
    {
        var f = new Fixture();

        await f.Heartbeat(Start.AddMinutes(5));

        f.Opener.Opened.Should().ContainSingle().Which.Onset.Should().Be(Start);
    }

    [Fact]
    public async Task A_heartbeat_older_than_the_hold_is_dropped_before_anything_is_read_or_written()
    {
        var f = new Fixture();

        await f.Heartbeat(Start - CameraMotionReporting.Hold - TimeSpan.FromMilliseconds(1));

        f.Opener.Opened.Should().BeEmpty();
        f.Store.Touches.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Switch")]
    [InlineData(null)]
    public async Task A_device_that_is_not_a_camera_is_refused_without_touching_redis(string? deviceType)
    {
        var f = new Fixture();

        await f.Heartbeat(deviceType: deviceType);

        f.Opener.Opened.Should().BeEmpty();
        f.Store.Touches.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_that_keeps_sending_heartbeats_though_it_is_not_a_camera_is_reported_once()
    {
        var f = new Fixture();

        await f.HeartbeatsEvery(CameraMotionReporting.RepeatEvery, 5, lag: null);
        f.Log.Warnings.Should().Be(0);

        for (var i = 0; i < 5; i++)
        {
            await f.Heartbeat(deviceType: "Switch");
        }

        f.Log.Warnings.Should().Be(1);
    }

    [Theory]
    [InlineData("ptz")]
    [InlineData("run")]
    public async Task A_heartbeat_whose_redis_call_fails_is_dropped_and_opens_nothing(string failingStep)
    {
        var f = new Fixture();
        f.Store.FailAt = failingStep;

        var act = () => f.Heartbeat();

        await act.Should().NotThrowAsync();
        f.Opener.Opened.Should().BeEmpty();
        f.Store.Touches.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_extension_neither_ends_the_stretch_nor_opens_another()
    {
        var f = new Fixture();
        await f.Heartbeat();
        f.Clock.UtcNow += TimeSpan.FromSeconds(2);
        f.Store.FailAt = "due";

        await f.Heartbeat();
        f.Clock.UtcNow += TimeSpan.FromSeconds(2);
        f.Store.FailAt = null;
        await f.Heartbeat();

        f.Opener.Opened.Should().ContainSingle("the stretch carried on through the failed heartbeat");
        f.Store.DueExtensions.Should().ContainSingle("only the heartbeat that reached Redis moved the end");
    }

    [Fact]
    public async Task An_outage_warns_once_and_a_recovery_re_arms_the_warning()
    {
        var f = new Fixture();
        f.Store.FailAt = "run";

        await f.Heartbeat();
        await f.Heartbeat();
        await f.Heartbeat();
        f.Log.Warnings.Should().Be(1);

        f.Store.FailAt = null;
        await f.Heartbeat();
        f.Store.FailAt = "run";
        await f.Heartbeat();

        f.Log.Warnings.Should().Be(2);
    }

    [Fact]
    public async Task An_opener_that_fails_does_not_fail_the_heartbeat()
    {
        var f = new Fixture();
        f.Opener.Throws = true;

        var act = () => f.Heartbeat();

        await act.Should().NotThrowAsync();
        f.Opener.Opened.Should().ContainSingle();
    }

    [Fact]
    public async Task A_stretch_whose_opening_failed_is_opened_by_the_next_heartbeat_of_its_run()
    {
        var f = new Fixture();
        f.Opener.Throws = true;
        await f.Heartbeat(Start.AddSeconds(-1));
        f.Opener.Throws = false;
        f.Clock.UtcNow += TimeSpan.FromSeconds(2);

        await f.Heartbeat();
        f.Clock.UtcNow += TimeSpan.FromSeconds(2);
        await f.Heartbeat();

        f.Opener.Opened.Should().HaveCount(2, "the retry opens it once and the run then only extends");
        f.Opener.Opened[1].StretchId.Should().Be(f.Opener.Opened[0].StretchId);
        f.Opener.Opened[1].Onset.Should().Be(Start.AddSeconds(-1), "the stretch keeps the onset of its run");
        f.Opener.Opened[1].Arrival.Should().Be(Start.AddSeconds(2));
        f.Store.DueExtensions.Should().ContainSingle().Which.StretchId.Should().Be(f.Opener.Opened[0].StretchId);
    }

    [Fact]
    public async Task A_start_that_got_no_answer_after_its_key_was_written_is_opened_by_the_next_heartbeat()
    {
        var f = new Fixture();
        f.Store.FailAt = "run-after-write";
        await f.Heartbeat(Start.AddSeconds(-1));
        f.Store.FailAt = null;
        f.Opener.Opened.Should().BeEmpty();
        f.Clock.UtcNow += TimeSpan.FromSeconds(2);

        await f.Heartbeat();

        var opened = f.Opener.Opened.Should().ContainSingle().Subject;
        opened.Onset.Should().Be(Start.AddSeconds(-1));
        f.Store.DueExtensions.Should().BeEmpty("the opening records the index entry");
    }

    [Fact]
    public async Task A_new_run_forgets_the_unopened_stretch_of_the_run_before_it()
    {
        var f = new Fixture();
        f.Opener.Throws = true;
        await f.Heartbeat();
        f.Opener.Throws = false;
        f.Clock.UtcNow += CameraMotionReporting.Hold + TimeSpan.FromSeconds(1);

        await f.Heartbeat();
        f.Clock.UtcNow += TimeSpan.FromSeconds(2);
        await f.Heartbeat();

        f.Opener.Opened.Should().HaveCount(2);
        f.Opener.Opened[1].StretchId.Should().NotBe(f.Opener.Opened[0].StretchId, "the lapsed run is not reopened");
        f.Store.DueExtensions.Should().ContainSingle().Which.StretchId.Should().Be(f.Opener.Opened[1].StretchId);
    }

    [Fact]
    public async Task An_opening_that_announced_its_stretch_before_failing_is_not_repeated_by_the_next_heartbeat()
    {
        var f = new Fixture();
        f.Opener.ThrowsAfterAnnouncing = true;
        await f.Heartbeat();
        f.Opener.ThrowsAfterAnnouncing = false;
        f.Clock.UtcNow += TimeSpan.FromSeconds(2);

        await f.Heartbeat();

        var opened = f.Opener.Opened.Should().ContainSingle().Subject;
        f.Store.DueExtensions.Should().ContainSingle().Which.StretchId.Should().Be(opened.StretchId);
        f.Log.Warnings.Should().Be(1);
    }

    [Fact]
    public async Task A_stretch_left_unopened_by_a_lapsed_run_does_not_keep_the_next_run_from_being_opened()
    {
        var f = new Fixture();
        f.Opener.Throws = true;
        await f.Heartbeat();
        f.Opener.Throws = false;
        f.Clock.UtcNow += CameraMotionReporting.Hold + TimeSpan.FromSeconds(1);
        var secondOnset = f.Clock.UtcNow;
        f.Store.FailAt = "run-after-write";
        await f.Heartbeat();
        f.Store.FailAt = null;
        f.Clock.UtcNow += TimeSpan.FromSeconds(2);

        await f.Heartbeat();

        f.Opener.Opened.Should().HaveCount(2);
        f.Opener.Opened[1].StretchId.Should().NotBe(f.Opener.Opened[0].StretchId);
        f.Opener.Opened[1].Onset.Should().Be(secondOnset, "the second run's stretch is the one opened");
    }

    [Fact]
    public async Task A_cancelled_heartbeat_propagates_the_cancellation()
    {
        var f = new Fixture();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => f.Gate.OnHeartbeatAsync(Camera, DeviceTypes.Camera, null, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        f.Opener.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stretch_is_opened_under_the_hosts_lifetime_so_the_callers_cancellation_cannot_strand_it()
    {
        var f = new Fixture();
        using var caller = new CancellationTokenSource();

        await f.Gate.OnHeartbeatAsync(Camera, DeviceTypes.Camera, null, caller.Token);
        await caller.CancelAsync();

        var token = f.Opener.Tokens.Should().ContainSingle().Subject;
        token.IsCancellationRequested.Should().BeFalse("the caller went away after the stretch started");
        f.Lifetime.StopApplication();
        token.IsCancellationRequested.Should().BeTrue("the host stopping is the only thing that abandons an opening");
    }
}
