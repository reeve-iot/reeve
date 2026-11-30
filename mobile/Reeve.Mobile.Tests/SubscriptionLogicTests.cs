using AwesomeAssertions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public class SubscriptionLogicTests
{
    private static SubscriptionLogic InlineLogic() => new(work => work());

    [Fact]
    public void Work_ShouldNotStart_BeforeRequest()
    {
        var logic = InlineLogic();
        var started = false;

        logic.SetWork(() =>
        {
            started = true;
            return Task.CompletedTask;
        });

        started.Should().BeFalse();
    }

    [Fact]
    public void Work_ShouldStart_WhenRequestCalledAfterSetWork()
    {
        var logic = InlineLogic();
        var started = false;
        logic.SetWork(() =>
        {
            started = true;
            return Task.CompletedTask;
        });

        logic.Request(1);

        started.Should().BeTrue();
    }

    [Fact]
    public void Work_ShouldStart_WhenSetWorkCalledAfterRequest()
    {
        var logic = InlineLogic();
        var started = false;
        logic.Request(1);

        logic.SetWork(() =>
        {
            started = true;
            return Task.CompletedTask;
        });

        started.Should().BeTrue();
    }

    [Fact]
    public void Work_ShouldNotStart_IfCancelledBeforeRequest()
    {
        var logic = InlineLogic();
        var started = false;
        logic.SetWork(() =>
        {
            started = true;
            return Task.CompletedTask;
        });

        logic.Cancel();
        logic.Request(1);

        started.Should().BeFalse();
        logic.IsCancelled.Should().BeTrue();
    }

    [Fact]
    public void Work_ShouldOnlyRunOnce_OnMultipleRequests()
    {
        var logic = InlineLogic();
        var callCount = 0;
        logic.SetWork(() =>
        {
            callCount++;
            return Task.CompletedTask;
        });

        logic.Request(1);
        logic.Request(1);
        logic.Request(1);

        callCount.Should().Be(1);
    }

    [Fact]
    public async Task Work_ShouldRunOnThePool_WhenNoStarterIsGiven()
    {
        var logic = new SubscriptionLogic();
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        logic.SetWork(() =>
        {
            ran.TrySetResult();
            return Task.CompletedTask;
        });

        logic.Request(1);

        await ran.Task;
    }
}
