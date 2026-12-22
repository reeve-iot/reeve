using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Grains;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class GrainWaitersTests
{
    private readonly GrainWaiters<int, string> waiters = new();

    [Fact]
    public async Task An_answer_reaches_everybody_who_waits_for_that_key_only()
    {
        var first = Wait(1);
        var second = Wait(1);
        var other = Wait(2);

        waiters.Answer(1, "done");

        (await first).Should().Be("done");
        (await second).Should().Be("done");
        other.IsCompleted.Should().BeFalse();
        waiters.Keys.Should().Equal(2);
    }

    [Fact]
    public async Task An_answer_given_while_the_waiter_is_still_looking_is_not_lost()
    {
        var answer = await waiters.WaitAsync(
            1,
            () =>
            {
                waiters.Answer(1, "done");
                return Task.CompletedTask;
            },
            CancellationToken.None);

        answer.Should().Be("done");
    }

    [Fact]
    public async Task A_waiter_that_gives_up_is_forgotten()
    {
        using var caller = new CancellationTokenSource();
        var waiting = waiters.WaitAsync(1, () => Task.CompletedTask, caller.Token);

        await caller.CancelAsync();

        await waiting.Awaiting(task => task).Should().ThrowAsync<OperationCanceledException>();
        waiters.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task A_look_that_throws_leaves_no_waiter_behind()
    {
        var waiting = waiters.WaitAsync(
            1, () => Task.FromException(new InvalidOperationException("unread")), CancellationToken.None);

        await waiting.Awaiting(task => task).Should().ThrowAsync<InvalidOperationException>();
        waiters.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task A_failure_reaches_everybody_who_waits_for_that_key_only()
    {
        var first = Wait(1);
        var second = Wait(1);
        var other = Wait(2);

        waiters.Fail(1, new InvalidOperationException("unread"));

        await first.Awaiting(task => task).Should().ThrowAsync<InvalidOperationException>().WithMessage("unread");
        await second.Awaiting(task => task).Should().ThrowAsync<InvalidOperationException>();
        other.IsCompleted.Should().BeFalse();
    }

    private Task<string> Wait(int key) => waiters.WaitAsync(key, () => Task.CompletedTask, CancellationToken.None);
}
