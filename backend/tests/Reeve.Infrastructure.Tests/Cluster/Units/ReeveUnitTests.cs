using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Xunit;
using ReeveOwnedUnit = Reeve.Application.Abstractions.IOwnedUnit;

namespace Reeve.Infrastructure.Tests.Cluster.Units;

public sealed class ReeveUnitTests
{
    private const string Kind = "test-unit";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly CountingTime time = new();
    private readonly HeldUnitKinds held = new();
    private readonly RecordingUnit inner = new();

    private ReeveUnit<RecordingUnit> Host() => new(inner, held, time, NullLogger<ReeveUnit<RecordingUnit>>.Instance);

    private static Task UntilAsync(Func<bool> condition) =>
        CountingTime.UntilAsync(condition, "the condition was expected to hold within 30 seconds");

    private Task UntilBackoffsArmedAsync(int count) => UntilAsync(() => time.Timers == count);

    [Fact]
    public async Task Acquire_starts_the_unit_and_keeps_the_tenure_open_until_stop()
    {
        using var stop = new CancellationTokenSource();
        var host = Host();

        var run = host.OnAcquiredAsync(new FakeContext(Kind), stop.Token);
        await UntilAsync(() => inner.Starts == 1);

        run.IsCompleted.Should().BeFalse("the library would otherwise read an early return as a finished unit");
        inner.StartToken.IsCancellationRequested.Should().BeFalse();

        await stop.CancelAsync();
        await run.WaitAsync(Limit);
        inner.StartToken.IsCancellationRequested.Should().BeTrue("the unit's loop is bound to the tenure's stop token");
    }

    [Fact]
    public async Task Loss_stops_the_unit()
    {
        using var stop = new CancellationTokenSource();
        var host = Host();
        var context = new FakeContext(Kind);
        var run = host.OnAcquiredAsync(context, stop.Token);
        await UntilAsync(() => inner.Starts == 1);

        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await run.WaitAsync(Limit);

        inner.Stops.Should().Be(1);
    }

    [Fact]
    public async Task A_start_that_throws_is_retried_with_a_backoff_until_it_succeeds()
    {
        inner.FailStarts = 2;
        using var stop = new CancellationTokenSource();
        var host = Host();

        var run = host.OnAcquiredAsync(new FakeContext(Kind), stop.Token);
        await UntilAsync(() => inner.Starts == 1);
        await UntilBackoffsArmedAsync(1);
        inner.Starts.Should().Be(1, "the retry waits out its backoff on the clock");

        time.Advance(ReeveUnit<RecordingUnit>.InitialBackoff);
        await UntilAsync(() => inner.Starts == 2);
        await UntilBackoffsArmedAsync(2);
        time.Advance(ReeveUnit<RecordingUnit>.MaxBackoff);
        await UntilAsync(() => inner.Starts == 3);

        run.IsCompleted.Should().BeFalse("the third start succeeded, so the tenure stays open");
        time.Advance(TimeSpan.FromHours(1));
        inner.Starts.Should().Be(3, "a start that succeeded is not repeated");

        await stop.CancelAsync();
        await run.WaitAsync(Limit);
    }

    [Fact]
    public async Task A_failing_start_stops_retrying_once_stop_fires_and_the_tenure_returns()
    {
        inner.FailStarts = int.MaxValue;
        using var stop = new CancellationTokenSource();
        var host = Host();

        var run = host.OnAcquiredAsync(new FakeContext(Kind), stop.Token);
        await UntilAsync(() => inner.Starts == 1);
        await UntilBackoffsArmedAsync(1);

        await stop.CancelAsync();
        await run.WaitAsync(Limit);
        time.Advance(TimeSpan.FromHours(1));

        inner.Starts.Should().Be(1, "a retry after stop would start a unit the library already considers stopping");
    }

    [Fact]
    public async Task The_held_kinds_follow_acquire_and_loss()
    {
        using var stop = new CancellationTokenSource();
        var host = Host();
        var context = new FakeContext(Kind);

        held.Snapshot().Should().BeEmpty();
        var run = host.OnAcquiredAsync(context, stop.Token);
        await UntilAsync(() => inner.Starts == 1);
        held.Snapshot().Should().Equal(Kind);

        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await run.WaitAsync(Limit);

        held.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task A_key_whose_start_keeps_throwing_is_still_held_and_loss_releases_it()
    {
        inner.FailStarts = int.MaxValue;
        using var stop = new CancellationTokenSource();
        var host = Host();
        var context = new FakeContext(Kind);

        var run = host.OnAcquiredAsync(context, stop.Token);
        await UntilAsync(() => inner.Starts == 1);
        held.Snapshot().Should().Equal(Kind);

        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await run.WaitAsync(Limit);

        held.Snapshot().Should().BeEmpty("the tenure is over although the unit never ran");
    }

    [Fact]
    public async Task A_loss_that_runs_before_the_acquire_starts_nothing_and_leaves_no_held_kind()
    {
        using var stop = new CancellationTokenSource();
        var host = Host();
        var context = new FakeContext(Kind);

        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await host.OnAcquiredAsync(context, stop.Token).WaitAsync(Limit);

        inner.Starts.Should().Be(0);
        held.Snapshot().Should().BeEmpty("the library starts the acquire with a cancelled token when the loss overtook it");
    }

    [Fact]
    public async Task A_second_tenure_after_a_loss_starts_the_unit_again()
    {
        var host = Host();
        var context = new FakeContext(Kind);

        for (var round = 1; round <= 2; round++)
        {
            using var stop = new CancellationTokenSource();
            var run = host.OnAcquiredAsync(context, stop.Token);
            await UntilAsync(() => inner.Starts == round);
            await stop.CancelAsync();
            await host.OnLostAsync(context);
            await run.WaitAsync(Limit);
        }

        inner.Stops.Should().Be(2);
        held.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_waiting_on_the_gate_behind_a_loss_does_not_start()
    {
        inner.StopBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var host = Host();
        var context = new FakeContext(Kind);

        var lost = host.OnLostAsync(context);
        lost.IsCompleted.Should().BeFalse("the loss holds the gate inside the unit's stop");
        var run = host.OnAcquiredAsync(context, stop.Token);
        run.IsCompleted.Should().BeFalse("the acquire passed its loop check and waits on the gate");

        await stop.CancelAsync();
        inner.StopBlock.SetResult();
        await lost.WaitAsync(Limit);
        await run.WaitAsync(Limit);

        inner.Starts.Should().Be(0, "the stop already ran, so a start now would never be undone");
        held.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task A_loss_during_a_start_in_flight_stops_only_after_the_start_returned()
    {
        inner.StartBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var host = Host();
        var context = new FakeContext(Kind);

        var run = host.OnAcquiredAsync(context, stop.Token);
        inner.Starts.Should().Be(1);
        await stop.CancelAsync();
        var lost = host.OnLostAsync(context);
        lost.IsCompleted.Should().BeFalse("the start in flight holds the gate the loss waits on");
        inner.Stops.Should().Be(0, "the stop waits for the start it undoes");

        inner.StartBlock.SetResult();
        await lost.WaitAsync(Limit);
        await run.WaitAsync(Limit);

        inner.Events.Should().Equal("start", "stop");
        held.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task The_backoff_doubles_between_failed_starts()
    {
        inner.FailStarts = 3;
        using var stop = new CancellationTokenSource();
        var host = Host();

        var run = host.OnAcquiredAsync(new FakeContext(Kind), stop.Token);
        await UntilBackoffsArmedAsync(1);
        time.Advance(ReeveUnit<RecordingUnit>.InitialBackoff);
        await UntilBackoffsArmedAsync(2);
        inner.Starts.Should().Be(2);

        time.Advance(ReeveUnit<RecordingUnit>.InitialBackoff);
        inner.Starts.Should().Be(2, "the second backoff is twice the first");

        time.Advance(ReeveUnit<RecordingUnit>.InitialBackoff);
        await UntilAsync(() => inner.Starts == 3);
        await stop.CancelAsync();
        await run.WaitAsync(Limit);
    }


    internal sealed class RecordingUnit : ReeveOwnedUnit
    {
        private readonly List<string> events = [];
        private int starts;
        private int stops;

        public int FailStarts { get; set; }

        public TaskCompletionSource? StartBlock { get; set; }

        public TaskCompletionSource? StopBlock { get; set; }

        public int Starts => Volatile.Read(ref starts);

        public int Stops => Volatile.Read(ref stops);

        public IReadOnlyList<string> Events
        {
            get
            {
                lock (events)
                {
                    return [.. events];
                }
            }
        }

        public CancellationToken StartToken { get; private set; }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            StartToken = cancellationToken;
            var attempt = Interlocked.Increment(ref starts);
            if (StartBlock is { } block)
            {
                await block.Task;
            }

            if (attempt <= FailStarts)
            {
                throw new InvalidOperationException("start failed");
            }

            Record("start");
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref stops);
            Record("stop");
            if (StopBlock is { } block)
            {
                await block.Task;
            }
        }

        private void Record(string what)
        {
            lock (events)
            {
                events.Add(what);
            }
        }
    }

    private sealed class FakeContext(string kind) : OwnedContext
    {
        public override string Kind => kind;

        public override string Key => kind;

        public override long Token => 1;

        public override IGeneration Configuration => throw new NotSupportedException();

        public override void EnsureOwner()
        {
        }

        public override Task EndAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
