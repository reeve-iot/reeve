using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Units;

public sealed class JobUnitTests
{
    private const string Kind = "test-job";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly CountingTime time = new();
    private readonly HeldUnitKinds held = new();
    private readonly RecordingJob job = new();

    private JobUnit<RecordingJob> Host() => new(job, held, time, NullLogger<JobUnit<RecordingJob>>.Instance);

    private static Task UntilAsync(Func<bool> condition) =>
        CountingTime.UntilAsync(condition, "the condition was expected to hold within 30 seconds");

    [Fact]
    public async Task Acquire_runs_the_job_with_the_tenure_and_keeps_it_open_until_stop()
    {
        using var stop = new CancellationTokenSource();
        var context = new TestOwnedContext(Kind);
        var host = Host();

        var run = host.OnAcquiredAsync(context, stop.Token);
        await UntilAsync(() => job.Runs == 1);

        job.Context.Should().BeSameAs(context, "the job asks the tenure before an external effect");
        run.IsCompleted.Should().BeFalse("the library would otherwise read an early return as a finished unit");
        job.StopToken.IsCancellationRequested.Should().BeFalse();

        await stop.CancelAsync();
        await run.WaitAsync(Limit);
        job.StopToken.IsCancellationRequested.Should().BeTrue("the job's loop is bound to the tenure's stop token");
    }

    [Fact]
    public async Task Loss_stops_the_job_and_the_loss_returns_only_after_the_job_did()
    {
        job.ExitDelay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var context = new TestOwnedContext(Kind);
        var host = Host();
        var run = host.OnAcquiredAsync(context, stop.Token);
        await UntilAsync(() => job.Runs == 1);

        await stop.CancelAsync();
        var lost = host.OnLostAsync(context);
        lost.IsCompleted.Should().BeFalse("the key may run elsewhere once the loss returned, so the job must be over first");
        await job.ExitReached.Task.WaitAsync(Limit);
        lost.IsCompleted.Should().BeFalse("the job is in its stop path and has not finished it");

        job.ExitDelay.SetResult();
        await lost.WaitAsync(Limit);
        await run.WaitAsync(Limit);
        job.Exits.Should().Be(1);
    }

    [Fact]
    public async Task A_job_that_throws_is_run_again_after_a_backoff_until_it_runs()
    {
        job.FailRuns = 2;
        using var stop = new CancellationTokenSource();
        var host = Host();

        var run = host.OnAcquiredAsync(new TestOwnedContext(Kind), stop.Token);
        await UntilAsync(() => job.Runs == 1);
        await UntilAsync(() => time.Timers == 1);
        job.Runs.Should().Be(1, "the second run waits out its backoff on the clock");

        time.Advance(OwnedUnitHost.InitialBackoff);
        await UntilAsync(() => job.Runs == 2);
        await UntilAsync(() => time.Timers == 2);
        time.Advance(OwnedUnitHost.MaxBackoff);
        await UntilAsync(() => job.Runs == 3);

        run.IsCompleted.Should().BeFalse("the third run is in its loop, so the tenure stays open");
        time.Advance(TimeSpan.FromHours(1));
        job.Runs.Should().Be(3, "a job that is running is not run again");

        await stop.CancelAsync();
        await run.WaitAsync(Limit);
    }

    [Fact]
    public async Task A_cancellation_that_is_not_the_stop_is_a_failure_and_the_job_is_run_again()
    {
        job.FailRuns = 1;
        job.FailWith = new OperationCanceledException();
        using var stop = new CancellationTokenSource();
        var run = Host().OnAcquiredAsync(new TestOwnedContext(Kind), stop.Token);
        await UntilAsync(() => job.Runs == 1);
        await UntilAsync(() => time.Timers == 1);

        time.Advance(OwnedUnitHost.InitialBackoff);
        await UntilAsync(() => job.Runs == 2);

        run.IsCompleted.Should().BeFalse("the tenure is still open, so the second run is in its loop");
        await stop.CancelAsync();
        await run.WaitAsync(Limit);
    }

    [Fact]
    public async Task The_backoff_doubles_between_failed_runs()
    {
        job.FailRuns = 3;
        using var stop = new CancellationTokenSource();
        var host = Host();

        var run = host.OnAcquiredAsync(new TestOwnedContext(Kind), stop.Token);
        await UntilAsync(() => time.Timers == 1);
        time.Advance(OwnedUnitHost.InitialBackoff);
        await UntilAsync(() => time.Timers == 2);
        job.Runs.Should().Be(2);

        time.Advance(OwnedUnitHost.InitialBackoff);
        job.Runs.Should().Be(2, "the second backoff is twice the first");

        time.Advance(OwnedUnitHost.InitialBackoff);
        await UntilAsync(() => job.Runs == 3);
        await stop.CancelAsync();
        await run.WaitAsync(Limit);
    }

    [Fact]
    public async Task A_failing_job_stops_being_run_once_stop_fires_and_the_tenure_returns()
    {
        job.FailRuns = int.MaxValue;
        using var stop = new CancellationTokenSource();
        var host = Host();

        var run = host.OnAcquiredAsync(new TestOwnedContext(Kind), stop.Token);
        await UntilAsync(() => time.Timers == 1);

        await stop.CancelAsync();
        await run.WaitAsync(Limit);
        time.Advance(TimeSpan.FromHours(1));

        job.Runs.Should().Be(1, "a run after stop would start a job the library already considers stopping");
    }

    [Fact]
    public async Task A_job_that_finishes_is_not_run_again_and_the_kind_stays_held()
    {
        job.FinishAfterFirstRun = true;
        using var stop = new CancellationTokenSource();
        var host = Host();

        var run = host.OnAcquiredAsync(new TestOwnedContext(Kind), stop.Token);
        await UntilAsync(() => job.Exits == 1);
        time.Advance(TimeSpan.FromHours(1));

        job.Runs.Should().Be(1);
        run.IsCompleted.Should().BeFalse("a finished job leaves the key owned until it is lost");
        held.Snapshot().Should().Equal(Kind);

        await stop.CancelAsync();
        await run.WaitAsync(Limit);
    }

    [Fact]
    public async Task A_job_refused_by_the_tenure_is_not_run_again()
    {
        job.FailWith = new OwnershipLostException();
        job.FailRuns = int.MaxValue;
        using var stop = new CancellationTokenSource();
        var host = Host();

        var run = host.OnAcquiredAsync(new TestOwnedContext(Kind), stop.Token);
        await UntilAsync(() => job.Runs == 1);
        time.Advance(TimeSpan.FromHours(1));

        job.Runs.Should().Be(1, "the tenure is ending, and the loss, not a retry, decides what happens next");
        time.Timers.Should().Be(0);

        await stop.CancelAsync();
        await run.WaitAsync(Limit);
    }

    [Fact]
    public async Task A_second_tenure_after_a_loss_runs_the_job_again()
    {
        var host = Host();
        var context = new TestOwnedContext(Kind);

        for (var round = 1; round <= 2; round++)
        {
            using var stop = new CancellationTokenSource();
            var run = host.OnAcquiredAsync(context, stop.Token);
            await UntilAsync(() => job.Runs == round);
            await stop.CancelAsync();
            await host.OnLostAsync(context);
            await run.WaitAsync(Limit);
        }

        job.Exits.Should().Be(2);
        held.Snapshot().Should().BeEmpty();
    }


    internal sealed class RecordingJob : IOwnedJob
    {
        private int runs;
        private int exits;

        public int FailRuns { get; set; }

        public Exception FailWith { get; set; } = new InvalidOperationException("run failed");

        public bool FinishAfterFirstRun { get; set; }

        public TaskCompletionSource? ExitDelay { get; set; }

        public TaskCompletionSource ExitReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Runs => Volatile.Read(ref runs);

        public int Exits => Volatile.Read(ref exits);

        public OwnedContext? Context { get; private set; }

        public CancellationToken StopToken { get; private set; }

        public async Task RunAsync(OwnedContext context, CancellationToken stop)
        {
            Context = context;
            StopToken = stop;
            var attempt = Interlocked.Increment(ref runs);
            try
            {
                if (attempt <= FailRuns)
                {
                    throw FailWith;
                }

                if (FinishAfterFirstRun)
                {
                    return;
                }

                await Task.Delay(Timeout.Infinite, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            finally
            {
                if (attempt > FailRuns)
                {
                    if (ExitDelay is { } delay)
                    {
                        ExitReached.TrySetResult();
                        await delay.Task.ConfigureAwait(false);
                    }

                    Interlocked.Increment(ref exits);
                }
            }
        }
    }
}
