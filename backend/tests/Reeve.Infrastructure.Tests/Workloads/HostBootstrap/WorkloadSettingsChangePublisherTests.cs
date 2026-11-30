using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Workloads.HostBootstrap;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class WorkloadSettingsChangePublisherTests
{
    [Fact]
    public async Task PublishAsync_CancelsAtFiveSecondsButNotBefore()
    {
        var publishToken = CancellationToken.None;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new FakeTimeProvider();

        var publishing = WorkloadSettingsChangePublisher.PublishAsync(
            async token =>
            {
                publishToken = token;
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
            NullLogger.Instance,
            "publish failed",
            time);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        time.Advance(TimeSpan.FromMilliseconds(4_900));
        publishToken.IsCancellationRequested.Should().BeFalse("the timeout is five seconds");

        time.Advance(TimeSpan.FromMilliseconds(100));
        await publishing.WaitAsync(TimeSpan.FromSeconds(1));

        publishToken.IsCancellationRequested.Should().BeTrue();
    }
}
