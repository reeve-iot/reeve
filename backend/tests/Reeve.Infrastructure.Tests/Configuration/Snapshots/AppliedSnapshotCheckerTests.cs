using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotCheckerTests : IAsyncDisposable
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider time = new();
    private readonly AppliedSnapshotCheckSchedule schedule = AppliedSnapshotCheckSchedule.Default;
    private readonly List<AppliedSnapshotChecker> started = [];
    private readonly RecordingLogger logger = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var checker in started) await checker.StopAsync(CancellationToken.None);
    }

    private async Task<AppliedSnapshotChecker> StartAsync(params IAppliedSnapshotDeclaration[] declarations)
    {
        var checker = new AppliedSnapshotChecker(declarations, schedule, time, logger);
        started.Add(checker);
        await checker.StartAsync(CancellationToken.None);
        return checker;
    }

    [Fact]
    public async Task Every_declaration_is_checked_as_soon_as_the_checker_starts()
    {
        var first = new FakeDeclaration("one");
        var second = new FakeDeclaration("two");

        await StartAsync(first, second);

        await Released(first.Checked);
        await Released(second.Checked);
    }

    [Fact]
    public async Task A_declaration_that_changes_is_checked_again_without_waiting_for_the_interval()
    {
        var declaration = new FakeDeclaration("one");
        await StartAsync(declaration);
        await Released(declaration.Checked);

        declaration.Change();

        await Released(declaration.Checked);
    }

    [Fact]
    public async Task Every_declaration_is_checked_again_when_the_interval_has_elapsed()
    {
        var declaration = new FakeDeclaration("one");
        await StartAsync(declaration);
        await Released(declaration.Checked);

        await AdvanceUntilCheckedAsync(declaration, schedule.Interval);
    }

    [Fact]
    public async Task A_checker_that_is_stopped_twice_at_once_stops_without_failing()
    {
        var checker = await StartAsync(new FakeDeclaration("one"));

        var stops = () => Task.WhenAll(checker.StopAsync(CancellationToken.None), checker.StopAsync(CancellationToken.None));

        await stops.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_checker_that_is_stopped_again_after_it_stopped_does_nothing()
    {
        var checker = await StartAsync(new FakeDeclaration("one"));
        await checker.StopAsync(CancellationToken.None);

        var again = () => checker.StopAsync(CancellationToken.None);

        await again.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_checker_that_never_started_can_be_stopped()
    {
        var checker = new AppliedSnapshotChecker([new FakeDeclaration("one")], schedule, time, NullLogger<AppliedSnapshotChecker>.Instance);

        var stop = () => checker.StopAsync(CancellationToken.None);

        await stop.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_stopped_checker_checks_no_more_changes()
    {
        var declaration = new FakeDeclaration("one");
        var checker = await StartAsync(declaration);
        await Released(declaration.Checked);
        await checker.StopAsync(CancellationToken.None);

        declaration.Subscribers.Should().Be(0, "a stopped checker listens to no change");
    }

    [Fact]
    public async Task A_declaration_that_changes_while_another_is_still_being_checked_is_checked_without_waiting_for_the_other()
    {
        var slow = new FakeDeclaration("slow") { Hangs = true };
        var other = new FakeDeclaration("other");
        await StartAsync(slow, other);
        await Released(slow.Checked);
        await Released(other.Checked);

        other.Change();

        await Released(other.Checked);
        slow.Completed.CurrentCount.Should().Be(0, "the slow check is still in flight");
    }

    [Fact]
    public async Task A_check_that_ignores_its_deadline_is_abandoned_and_not_started_again_while_it_still_runs()
    {
        var stuck = new FakeDeclaration("stuck") { IgnoresDeadline = true };
        await StartAsync(stuck);
        await Released(stuck.Checked);
        time.Advance(schedule.Budget + AppliedSnapshotCheckSchedule.AbandonGrace);
        await logger.Seen("was abandoned");

        stuck.Change();

        await logger.Seen("still running");
        stuck.Starts.Should().Be(1, "a check that ignores its deadline is not piled up with another one");
    }

    [Fact]
    public async Task A_check_that_ignores_its_deadline_is_checked_again_once_it_has_finished()
    {
        var stuck = new FakeDeclaration("stuck") { IgnoresDeadline = true };
        await StartAsync(stuck);
        await Released(stuck.Checked);
        time.Advance(schedule.Budget + AppliedSnapshotCheckSchedule.AbandonGrace);
        await logger.Seen("was abandoned");
        stuck.Finish();
        await Released(stuck.Completed);

        await AdvanceUntilCheckedAsync(stuck, schedule.Interval);
    }

    [Fact]
    public async Task A_declaration_whose_check_does_not_answer_does_not_hold_back_the_check_of_another()
    {
        var hanging = new FakeDeclaration("hanging") { Hangs = true };
        var other = new FakeDeclaration("other");

        await StartAsync(hanging, other);

        await Released(other.Checked);
        await Released(hanging.Checked);
        hanging.Completed.CurrentCount.Should().Be(0);
        time.Advance(schedule.Budget);
        await Released(hanging.Completed);
    }

    [Fact]
    public async Task A_declaration_whose_check_fails_does_not_stop_the_checker_from_checking_the_next_change()
    {
        var declaration = new FakeDeclaration("one") { Fails = true };
        await StartAsync(declaration);
        await Released(declaration.Checked);
        declaration.Fails = false;

        declaration.Change();

        await Released(declaration.Completed);
    }

    private static async Task Released(SemaphoreSlim signal) =>
        (await signal.WaitAsync(Guard)).Should().BeTrue("the checker should have reached it within {0}", Guard);

    private async Task AdvanceUntilCheckedAsync(FakeDeclaration declaration, TimeSpan step)
    {
        using var bound = new CancellationTokenSource(Guard);
        while (!await declaration.Checked.WaitAsync(TimeSpan.FromMilliseconds(50), bound.Token)) time.Advance(step);
    }

    private sealed class FakeDeclaration(string feature) : IAppliedSnapshotDeclaration
    {
        public string Feature { get; } = feature;

        public SemaphoreSlim Checked { get; } = new(0);

        public SemaphoreSlim Completed { get; } = new(0);

        public bool Hangs { get; init; }

        public bool IgnoresDeadline { get; init; }

        public bool Fails { get; set; }

        private Action? changed;
        private int starts;
        private readonly TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Subscribers => changed?.GetInvocationList().Length ?? 0;

        public int Starts => Volatile.Read(ref starts);

        public void Finish() => finish.TrySetResult();

        public event Action? Changed
        {
            add => changed += value;
            remove => changed -= value;
        }

        public void Change() => changed?.Invoke();

        public DeclaredSnapshotStatus Status() => new(Feature, null, null, []);

        public string? CandidateSha => null;

        public async Task CheckAsync(CancellationToken deadline, CancellationToken abandon, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref starts);
            Checked.Release();
            if (Fails) throw new InvalidOperationException("The check failed.");
            if (IgnoresDeadline) await finish.Task;
            if (Hangs)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, deadline);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                }
            }

            Completed.Release();
        }
    }

    private sealed class RecordingLogger : ILogger<AppliedSnapshotChecker>
    {
        private readonly List<(string Message, TaskCompletionSource Signal)> waiting = [];
        private readonly List<string> lines = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            lock (waiting)
            {
                lines.Add(line);
                foreach (var (message, signal) in waiting.Where(item => line.Contains(item.Message, StringComparison.Ordinal))) signal.TrySetResult();
            }
        }

        public async Task Seen(string message)
        {
            TaskCompletionSource signal;
            lock (waiting)
            {
                signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (lines.Any(line => line.Contains(message, StringComparison.Ordinal))) signal.SetResult();
                else waiting.Add((message, signal));
            }

            await signal.Task.WaitAsync(Guard);
        }
    }
}
