using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Locks;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class ClusterWorkflowLeaderGateTests
{
    private const string Key = "WorkflowVersionRetention_Leader";

    private readonly ISessionLocks locks = Substitute.For<ISessionLocks>();
    private readonly IAsyncDisposable held = Substitute.For<IAsyncDisposable>();

    [Fact]
    public async Task The_work_runs_under_the_lock_which_is_released_afterwards()
    {
        locks.TryAcquireAsync(Key, Arg.Any<CancellationToken>()).Returns(held);
        var releasedDuringWork = 1;

        await Gate.RunUnderLeaderAsync(Key, _ =>
        {
            releasedDuringWork = held.ReceivedCalls().Count();
            return Task.CompletedTask;
        }, CancellationToken.None);

        releasedDuringWork.Should().Be(0);
        await held.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task Work_that_throws_releases_the_lock()
    {
        locks.TryAcquireAsync(Key, Arg.Any<CancellationToken>()).Returns(held);

        var run = () => Gate.RunUnderLeaderAsync(Key, _ => throw new InvalidOperationException("the sweep failed"), CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("the sweep failed");
        await held.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_lock_held_elsewhere_skips_the_work()
    {
        locks.TryAcquireAsync(Key, Arg.Any<CancellationToken>()).Returns((IAsyncDisposable?)null);
        var ran = false;

        await Gate.RunUnderLeaderAsync(Key, _ =>
        {
            ran = true;
            return Task.CompletedTask;
        }, CancellationToken.None);

        ran.Should().BeFalse();
    }

    private ClusterWorkflowLeaderGate Gate => new(locks);
}
