using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class MotionStretchCloserTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Camera = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid Stretch = Guid.Parse("cccccccc-0000-0000-0000-000000000001");

    private readonly CountingFakeTimeProvider time = new(Start);
    private readonly IMotionStretchLedger ledger = Substitute.For<IMotionStretchLedger>();
    private readonly IMotionCameraCheck cameras = Substitute.For<IMotionCameraCheck>();
    private readonly IMotionEdgePublisher edges = Substitute.For<IMotionEdgePublisher>();
    private readonly MotionStretchCloser closer;

    public MotionStretchCloserTests()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        closer = new MotionStretchCloser(ledger, cameras, edges, time, lifetime, NullLogger<MotionStretchCloser>.Instance);
        cameras.ExistsAsync(default, default).ReturnsForAnyArgs(true);
        ledger.GetRunStateAsync(default, default).ReturnsForAnyArgs(new MotionRunState(null, TimeSpan.Zero));
        ledger.TryClaimAsync(default, default).ReturnsForAnyArgs(true);
        ledger.GetEntryAsync(default, default).ReturnsForAnyArgs(new MotionStretchEntry(Start, true));
        ExpectedEnd(Start.AddSeconds(6));
    }

    public void Dispose() => closer.Dispose();

    private void ExpectedEnd(DateTimeOffset? end) =>
        ledger.GetExpectedEndAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult(end));

    private int Looks => ledger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IMotionStretchLedger.GetExpectedEndAsync));

    [Fact]
    public async Task A_cancellation_that_is_not_the_callers_is_a_failed_close_that_is_tried_again()
    {
        ledger.GetExpectedEndAsync(default, default, default).ThrowsAsyncForAnyArgs(new TaskCanceledException("an inner timeout"));

        var outcome = await closer.CloseAsync(Camera, Stretch, CancellationToken.None);

        outcome.Should().Be(MotionCloseOutcome.Failed);
        ExpectedEnd(null);
        time.Advance(TimeSpan.FromSeconds(1));
        Looks.Should().Be(2, "the close was re-armed with the first backoff");
    }

    [Fact]
    public async Task A_cancellation_of_the_callers_own_token_ends_the_close_without_a_retry()
    {
        using var cancellation = new CancellationTokenSource();
        ledger.GetExpectedEndAsync(default, default, default).ThrowsAsyncForAnyArgs(new OperationCanceledException(cancellation.Token));
        await cancellation.CancelAsync();

        var act = () => closer.CloseAsync(Camera, Stretch, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        time.Advance(TimeSpan.FromMinutes(1));
        Looks.Should().Be(1);
    }

    [Fact]
    public async Task A_database_that_cannot_answer_does_not_stop_the_stop()
    {
        cameras.ExistsAsync(default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("the database is down"));

        var outcome = await closer.CloseAsync(Camera, Stretch, CancellationToken.None);

        outcome.Should().Be(MotionCloseOutcome.Closed);
        await edges.Received(1).PublishStoppedAsync(Camera, Stretch, Start, Arg.Any<CancellationToken>());
        await ledger.Received(1).CompleteAsync(Camera, Stretch, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_member_without_a_record_is_dropped_and_nothing_is_published_for_it()
    {
        ledger.GetEntryAsync(default, default).ReturnsForAnyArgs(Task.FromResult<MotionStretchEntry?>(null));

        var outcome = await closer.CloseAsync(Camera, Stretch, CancellationToken.None);

        outcome.Should().Be(MotionCloseOutcome.Dropped);
        await edges.DidNotReceiveWithAnyArgs().PublishStartedAsync(default, default, default, default);
        await edges.DidNotReceiveWithAnyArgs().PublishStoppedAsync(default, default, default, default);
        await ledger.Received(1).CompleteAsync(Camera, Stretch, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Arming_a_stretch_again_replaces_its_timer_instead_of_stacking_another()
    {
        ExpectedEnd(null);
        closer.Arm(Camera, Stretch, TimeSpan.FromSeconds(10));
        closer.Arm(Camera, Stretch, TimeSpan.FromSeconds(2));

        time.Advance(TimeSpan.FromSeconds(2));
        Looks.Should().Be(1, "the second arming won");
        time.Advance(TimeSpan.FromSeconds(30));
        Looks.Should().Be(1, "the first timer was disposed and never fires");
    }

    [Fact]
    public void A_replaced_timer_does_not_fire_at_its_own_time()
    {
        ExpectedEnd(null);
        closer.Arm(Camera, Stretch, TimeSpan.FromSeconds(2));
        closer.Arm(Camera, Stretch, TimeSpan.FromSeconds(10));

        time.Advance(TimeSpan.FromSeconds(9));
        Looks.Should().Be(0);
        time.Advance(TimeSpan.FromSeconds(1));
        Looks.Should().Be(1);
    }

    [Fact]
    public void Disposing_the_closer_cancels_its_timers_and_ignores_later_arms()
    {
        ExpectedEnd(null);
        closer.Arm(Camera, Stretch, TimeSpan.FromSeconds(2));

        closer.Dispose();
        closer.Arm(Camera, Guid.NewGuid(), TimeSpan.FromSeconds(1));
        time.Advance(TimeSpan.FromMinutes(1));

        Looks.Should().Be(0);
    }

    [Fact]
    public async Task A_cancellation_that_is_not_the_hosts_in_one_tick_does_not_end_the_probe_loop()
    {
        var reads = 0;
        ledger.GetOverdueAsync(default, default, default).ReturnsForAnyArgs(_ =>
        {
            return ++reads == 1
                ? Task.FromException<IReadOnlyList<string>>(new TaskCanceledException("an inner timeout"))
                : Task.FromResult<IReadOnlyList<string>>([]);
        });
        using var probe = new MotionStretchProbe(closer, time, NullLogger<MotionStretchProbe>.Instance);
        var timersBefore = time.TimersCreated;
        await probe.StartAsync(CancellationToken.None);
        await WaitUntil(() => time.TimersCreated > timersBefore);

        time.Advance(MotionStretchTiming.ProbeEvery);
        await WaitUntil(() => Volatile.Read(ref reads) == 1);
        time.Advance(MotionStretchTiming.ProbeEvery);
        await WaitUntil(() => Volatile.Read(ref reads) == 2);

        await probe.StopAsync(CancellationToken.None);
        Volatile.Read(ref reads).Should().Be(2, "the loop survived the first tick's cancellation");
    }

    private static Task WaitUntil(Func<bool> condition) => Spin.UntilAsync(condition);

    [Fact]
    public async Task An_opening_whose_announced_mark_fails_after_the_started_edge_says_it_was_announced()
    {
        var opener = new MotionStretchOpener(ledger, closer, edges, time, NullLogger<MotionStretchOpener>.Instance);
        ledger.GetOpenStretchAsync(default, default).ReturnsForAnyArgs(Task.FromResult<Guid?>(null));
        ledger.MarkAnnouncedAsync(default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("redis hiccup"));

        var open = () => opener.OpenAsync(Camera, Stretch, Start, Start, CancellationToken.None);

        await open.Should().ThrowAsync<MotionStartAnnouncedException>();
        await edges.Received(1).PublishStartedAsync(Camera, Stretch, Start, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_opening_whose_started_edge_failed_is_not_said_to_be_announced()
    {
        var opener = new MotionStretchOpener(ledger, closer, edges, time, NullLogger<MotionStretchOpener>.Instance);
        ledger.GetOpenStretchAsync(default, default).ReturnsForAnyArgs(Task.FromResult<Guid?>(null));
        edges.PublishStartedAsync(default, default, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("feed down"));

        var open = () => opener.OpenAsync(Camera, Stretch, Start, Start, CancellationToken.None);

        (await open.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("feed down");
        await ledger.DidNotReceiveWithAnyArgs().MarkAnnouncedAsync(default, default);
    }

    [Fact]
    public async Task A_gate_key_that_cannot_be_read_does_not_keep_the_stretch_from_being_announced()
    {
        var opener = new MotionStretchOpener(ledger, closer, edges, time, NullLogger<MotionStretchOpener>.Instance);
        ledger.GetOpenStretchAsync(default, default).ReturnsForAnyArgs(Task.FromResult<Guid?>(null));
        ledger.GetRunStateAsync(default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("redis hiccup"));

        await opener.OpenAsync(Camera, Stretch, Start, Start, CancellationToken.None);

        await edges.Received(1).PublishStartedAsync(Camera, Stretch, Start, Arg.Any<CancellationToken>());
        await ledger.Received(1).MarkAnnouncedAsync(Stretch, Arg.Any<CancellationToken>());
        await ledger.DidNotReceiveWithAnyArgs().ExtendExpectedEndAsync(default, default, default, default);
    }

    [Fact]
    public async Task A_cancellation_that_is_not_the_callers_while_waiting_for_the_previous_closer_still_opens_the_stretch()
    {
        var previous = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
        var opener = new MotionStretchOpener(ledger, closer, edges, time, NullLogger<MotionStretchOpener>.Instance);
        ledger.GetOpenStretchAsync(default, default).ReturnsForAnyArgs(Task.FromResult<Guid?>(previous));
        ledger.TryClaimAsync(default, default).ReturnsForAnyArgs(false);
        var looks = 0;
        ledger.GetExpectedEndAsync(default, default, default).ReturnsForAnyArgs(_ =>
            ++looks == 1 ? Task.FromResult<DateTimeOffset?>(Start.AddSeconds(-20)) : Task.FromException<DateTimeOffset?>(new TaskCanceledException("an inner timeout")));

        await opener.OpenAsync(Camera, Stretch, Start, Start, CancellationToken.None);

        await edges.Received(1).PublishStartedAsync(Camera, Stretch, Start, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task An_opening_whose_predecessor_wait_is_used_up_announces_at_once_without_polling_or_a_warning(long ticksPastTheWait)
    {
        var previous = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
        var logger = new RecordingLogger<MotionStretchOpener>();
        var opener = new MotionStretchOpener(ledger, closer, edges, time, logger);
        ledger.GetOpenStretchAsync(default, default).ReturnsForAnyArgs(Task.FromResult<Guid?>(previous));
        ledger.TryClaimAsync(default, default).ReturnsForAnyArgs(false);
        var looks = 0;
        ledger.GetExpectedEndAsync(default, default, default).ReturnsForAnyArgs(_ =>
        {
            var look = Interlocked.Increment(ref looks);
            if (look == 2)
            {
                time.Advance(MotionStretchTiming.PredecessorWait + TimeSpan.FromTicks(ticksPastTheWait));
            }

            return Task.FromResult<DateTimeOffset?>(look <= 20 ? Start.AddSeconds(-20) : null);
        });

        await opener.OpenAsync(Camera, Stretch, Start, Start, CancellationToken.None);

        Volatile.Read(ref looks).Should().Be(2, "the deadline had passed at the first look, so there is no second one");
        await edges.Received(1).PublishStartedAsync(Camera, Stretch, Start, Arg.Any<CancellationToken>());
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning, "running out of time is the normal end of the wait");
    }
}
