using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class PluginRollTurnDrainTests
{
    private static readonly TimeSpan Drain = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly PluginRollTurnsInFlight _inFlight = new();
    private readonly FakeTimeProvider _time = new();
    private readonly PluginRollTurnDrain _drain;

    public PluginRollTurnDrainTests() =>
        _drain = new PluginRollTurnDrain(
            _inFlight, Options.Create(new PluginRollOptions { TurnDrainSeconds = (int)Drain.TotalSeconds }),
            new PluginRollMonotonicClock(_time), NullLogger<PluginRollTurnDrain>.Instance);

    [Fact]
    public async Task Shutdown_with_no_turn_in_flight_does_not_wait()
    {
        await _drain.StopAsync(CancellationToken.None).WaitAsync(Wait);
    }

    [Fact]
    public async Task Shutdown_waits_for_a_turn_in_flight_to_release()
    {
        var turn = _inFlight.Enter();

        var stop = _drain.StopAsync(CancellationToken.None);
        stop.IsCompleted.Should().BeFalse("the turn has not released");

        turn.Dispose();
        await stop.WaitAsync(Wait);
    }

    [Fact]
    public async Task Shutdown_stops_waiting_after_the_drain_time()
    {
        using var turn = _inFlight.Enter();

        var stop = _drain.StopAsync(CancellationToken.None);
        _time.Advance(Drain - TimeSpan.FromMilliseconds(1));
        stop.IsCompleted.Should().BeFalse("the drain time has not passed");

        _time.Advance(TimeSpan.FromMilliseconds(1));
        await stop.WaitAsync(Wait);
        _inFlight.Count.Should().Be(1, "the turn that did not release in time is left behind");
    }

    [Fact]
    public async Task Shutdown_waits_for_every_turn_not_only_the_first()
    {
        var first = _inFlight.Enter();
        var second = _inFlight.Enter();

        var stop = _drain.StopAsync(CancellationToken.None);
        var empty = _inFlight.WhenEmpty;
        first.Dispose();
        empty.IsCompleted.Should().BeFalse("one turn is still in flight");
        _inFlight.Count.Should().Be(1);
        stop.IsCompleted.Should().BeFalse();

        second.Dispose();
        await stop.WaitAsync(Wait);
    }

    [Fact]
    public async Task The_hosts_shutdown_token_ends_the_wait_without_throwing()
    {
        using var turn = _inFlight.Enter();
        using var host = new CancellationTokenSource();

        var stop = _drain.StopAsync(host.Token);
        await host.CancelAsync();

        await stop.WaitAsync(Wait);
        _inFlight.Count.Should().Be(1);
    }
}
