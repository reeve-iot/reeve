using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Devices;
using Xunit;
using Reeve.Infrastructure.Tests.Cluster;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceHistorySweepSignalTests
{
    private static readonly TimeSpan Period = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task A_request_wakes_a_waiting_sweep_before_the_period_ends()
    {
        var clock = new FakeTimeProvider();
        var signal = new DeviceHistorySweepSignal(clock, new FakeClusterBus());
        var waiting = signal.WaitAsync(Period, CancellationToken.None);
        waiting.IsCompleted.Should().BeFalse();

        signal.Request();

        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Requests_made_before_the_sweep_wakes_are_one_wake()
    {
        var clock = new FakeTimeProvider();
        var signal = new DeviceHistorySweepSignal(clock, new FakeClusterBus());
        signal.Request();
        signal.Request();
        signal.Request();

        await signal.WaitAsync(Period, CancellationToken.None);
        var second = signal.WaitAsync(Period, CancellationToken.None);

        second.IsCompleted.Should().BeFalse("the three requests were consumed by one wake");
        clock.Advance(Period);
        await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Without_a_request_the_wait_ends_when_the_period_has_passed()
    {
        var clock = new FakeTimeProvider();
        var signal = new DeviceHistorySweepSignal(clock, new FakeClusterBus());
        var waiting = signal.WaitAsync(Period, CancellationToken.None);

        clock.Advance(Period - TimeSpan.FromSeconds(1));
        waiting.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(1));

        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Stopping_the_host_cancels_the_wait()
    {
        var signal = new DeviceHistorySweepSignal(new FakeTimeProvider(), new FakeClusterBus());
        using var stopping = new CancellationTokenSource();
        var waiting = signal.WaitAsync(Period, stopping.Token);

        await stopping.CancelAsync();

        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void A_request_never_blocks_however_many_are_made()
    {
        var signal = new DeviceHistorySweepSignal(new FakeTimeProvider(), new FakeClusterBus());

        var act = () =>
        {
            for (var i = 0; i < 10_000; i++)
            {
                signal.Request();
            }
        };

        act.Should().NotThrow();
    }
}
