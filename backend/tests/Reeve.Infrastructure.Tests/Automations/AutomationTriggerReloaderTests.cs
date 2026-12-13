using AwesomeAssertions;
using System.Runtime.ExceptionServices;
using Reeve.Infrastructure.Automations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class AutomationTriggerReloaderTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly AutomationTriggerReloader _reloader;

    public AutomationTriggerReloaderTests() => _reloader = TestTriggerSync.Reloader();

    [Fact]
    public void A_sync_request_wakes_both_lanes_here()
    {
        using var leaderLane = _reloader.SubscribeSyncRequests();
        using var feedLane = _reloader.SubscribeSyncRequests();

        _reloader.RequestSyncHere();

        leaderLane.TryTake().Should().BeTrue("the trigger host's lane re-reads the rows now");
        feedLane.TryTake().Should().BeTrue("the feed-driven lane re-reads the rows now");
    }

    [Fact]
    public void A_restart_for_a_factory_swapped_here_wakes_the_local_lane()
    {
        using var lane = _reloader.SubscribeSyncRequests();

        _reloader.RequestTypeRestartHere("acme.trigger");

        lane.TryTake().Should().BeTrue();
        _reloader.DrainTypeRestarts(_ => true).Should().Equal("acme.trigger");
    }





    [Fact]
    public void A_lane_that_left_is_not_woken()
    {
        var gone = _reloader.SubscribeSyncRequests();
        gone.Dispose();

        _reloader.RequestSyncHere();

        gone.TryTake().Should().BeFalse();
    }

    [Fact]
    public async Task A_waiting_lane_returns_on_a_request_long_before_its_backstop()
    {
        using var lane = _reloader.SubscribeSyncRequests();
        var wait = lane.WaitAsync(TimeSpan.FromHours(1), CancellationToken.None);

        _reloader.RequestSyncHere();

        (await wait.WaitAsync(Patience)).Should().BeTrue();
        lane.TryTake().Should().BeFalse("the wait consumed the request it returned for");
    }

    private static readonly AsyncLocal<bool> CountTimeoutExceptions = new();

    [Fact]
    public async Task A_waiting_lane_syncs_on_its_backstop_with_no_request()
    {
        using var lane = _reloader.SubscribeSyncRequests();
        var timeoutExceptions = 0;
        EventHandler<FirstChanceExceptionEventArgs> handler = (_, args) =>
        {
            if (CountTimeoutExceptions.Value
                && args.Exception is OperationCanceledException
                && args.Exception.StackTrace?.Contains(nameof(AutomationTriggerReloader), StringComparison.Ordinal) == true)
                Interlocked.Increment(ref timeoutExceptions);
        };
        AppDomain.CurrentDomain.FirstChanceException += handler;
        CountTimeoutExceptions.Value = true;

        try
        {
            (await lane.WaitAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None).WaitAsync(Patience))
                .Should().BeFalse("no request arrived before the backstop");
            Volatile.Read(ref timeoutExceptions).Should().Be(0,
                "a normal timeout must not use cancellation as its control flow");
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= handler;
        }
    }

    [Fact]
    public async Task A_waiting_lane_throws_when_its_host_stops()
    {
        using var lane = _reloader.SubscribeSyncRequests();
        using var stop = new CancellationTokenSource();
        var wait = lane.WaitAsync(TimeSpan.FromHours(1), stop.Token);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

}
