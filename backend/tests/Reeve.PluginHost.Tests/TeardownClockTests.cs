using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class TeardownClockTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_step_that_ends_in_time_is_awaited()
    {
        var time = new FakeTimeProvider();
        var clock = new TeardownClock(Budget, time);
        var step = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var waiting = clock.WaitAsync(step.Task);
        time.Advance(TimeSpan.FromSeconds(10));
        step.SetResult();

        (await waiting.WaitAsync(HangGuard)).Should().BeTrue();
        clock.Ended.Should().BeFalse();
    }

    [Fact]
    public async Task Steps_share_one_budget()
    {
        var time = new FakeTimeProvider();
        var clock = new TeardownClock(Budget, time);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstWaiting = clock.WaitAsync(first.Task);
        time.Advance(TimeSpan.FromSeconds(20));
        first.SetResult();
        var firstEnded = await firstWaiting.WaitAsync(HangGuard);
        var secondWaiting = clock.WaitAsync(second.Task);
        time.Advance(TimeSpan.FromSeconds(4));
        secondWaiting.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(1));
        var secondEnded = await secondWaiting.WaitAsync(HangGuard);

        firstEnded.Should().BeTrue();
        secondEnded.Should().BeFalse();
        clock.Ended.Should().BeTrue();
    }

    [Fact]
    public async Task After_the_budget_no_step_is_awaited()
    {
        var time = new FakeTimeProvider();
        var clock = new TeardownClock(Budget, time);
        time.Advance(Budget);
        var step = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var waiting = clock.WaitAsync(step.Task);

        waiting.IsCompleted.Should().BeTrue("a clock that has ended waits for nothing");
        (await waiting).Should().BeFalse();
        step.SetResult();
    }

    [Fact]
    public async Task A_step_left_behind_is_not_cancelled()
    {
        var time = new FakeTimeProvider();
        var clock = new TeardownClock(Budget, time);
        using var cancellation = new CancellationTokenSource();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step = running.Task.WaitAsync(cancellation.Token);

        var waiting = clock.WaitAsync(step);
        time.Advance(Budget);
        var inTime = await waiting.WaitAsync(HangGuard);
        var cancelledByClock = cancellation.IsCancellationRequested || step.IsCanceled || step.IsFaulted;
        running.SetResult();
        await step.WaitAsync(HangGuard);

        inTime.Should().BeFalse();
        cancelledByClock.Should().BeFalse("the budget ends the wait and never the work");
        step.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task A_step_that_failed_inside_the_budget_has_ended()
    {
        var time = new FakeTimeProvider();
        var clock = new TeardownClock(Budget, time);
        var step = Task.FromException(new InvalidOperationException("step failed"));

        var inTime = await clock.WaitAsync(step);

        inTime.Should().BeTrue();
        step.Exception!.GetBaseException().Message.Should().Be("step failed");
    }

    [Fact]
    public void The_overrun_names_the_subject_the_budget_and_the_step()
    {
        var clock = new TeardownClock(Budget, new FakeTimeProvider());
        clock.Enter("the plugin's DisposeAsync");

        var overran = clock.Overran("the instance 0123");

        overran.Message.Should().Be("The teardown of the instance 0123 did not end within 25 s at the plugin's DisposeAsync; it continues in the pool.");
    }

    [Fact]
    public void Teardowns_on_one_clock_name_their_own_steps_and_end_together()
    {
        var time = new FakeTimeProvider();
        var clock = new TeardownClock(Budget, time);
        var first = clock.Fork();
        var second = clock.Fork();

        first.Enter("the first step");
        second.Enter("the second step");
        time.Advance(Budget);

        first.Overran("one").Message.Should().Contain("at the first step");
        second.Overran("two").Message.Should().Contain("at the second step");
        first.Ended.Should().BeTrue();
        second.Ended.Should().BeTrue();
    }
}
