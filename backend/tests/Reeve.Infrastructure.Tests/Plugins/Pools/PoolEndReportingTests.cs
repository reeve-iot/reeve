using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolEndReportingTests
{
    private const string RestartCounter = "reeve_pool_restarts_total";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_pool_that_ends_unasked_is_logged_at_error_with_its_last_output()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);

        for (var number = 1; number <= 25; number++)
        {
            process.EmitOutput($"stack line {number}");
        }

        process.Exit(134);
        process.ClosePoolSide();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

        var errors = rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Error).ToList();
        errors.Should().ContainSingle();
        var message = errors[0].Message;
        message.Should().Contain("default").And.Contain("PeerClosed").And.Contain("134");
        message.Should().Contain("stack line 25").And.Contain("stack line 6");
        message.Should().NotContain("stack line 5" + Environment.NewLine);
        message.Split('\n').Count(line => line.Contains("stack line", StringComparison.Ordinal)).Should().Be(20);
    }

    [Fact]
    public async Task A_pool_killed_after_its_session_ended_is_not_reported_as_asked_to_stop()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);

        process.ClosePoolSide();
        await process.Killed.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

        rig.Logs.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Error && entry.Message.Contains("asked to stop: False") && entry.Message.Contains("killed: True"));
    }

    [Fact]
    public async Task A_pool_that_exits_zero_after_it_was_asked_to_stop_logs_nothing_at_error()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);
        process.EmitOutput("goodbye");

        await rig.StopAsync();

        (await process.Exited).Should().Be(0);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task A_pool_that_exits_non_zero_after_it_was_asked_to_stop_is_logged_at_error()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);
        process.EmitOutput("shutdown went wrong");
        process.Exit(1);

        await rig.StopAsync();

        rig.Logs.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Error && entry.Message.Contains("shutdown went wrong") && entry.Message.Contains("exit code 1"));
    }

    [Fact]
    public async Task Dropped_output_lines_are_reported_when_the_process_is_released()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);
        process.DroppedOutputLines = 7;

        process.Exit(1);
        process.ClosePoolSide();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

        rig.Logs.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("default") && entry.Message.Contains("dropped 7"));
    }

    [Fact]
    public async Task No_dropped_lines_are_reported_when_none_were_dropped()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);

        process.Exit(1);
        process.ClosePoolSide();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("dropped"));
    }

    [Fact]
    public async Task A_restart_of_the_pool_is_counted()
    {
        await using var rig = new SupervisorRig();
        var measurements = new List<(long Value, string? PoolId)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, subscriber) =>
        {
            if (instrument.Name == RestartCounter && ReferenceEquals(instrument.Meter.Scope, rig.Supervisor.Metrics))
            {
                subscriber.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var poolId = tags.ToArray().Where(tag => tag.Key == "pool_id").Select(tag => tag.Value as string).SingleOrDefault();
            lock (measurements)
            {
                measurements.Add((value, poolId));
            }
        });
        listener.Start();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);

        process.Exit(1);
        process.ClosePoolSide();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

        lock (measurements)
        {
            measurements.Should().Equal([(1L, "default")]);
        }
    }

    [Fact]
    public async Task A_pool_that_is_stopped_with_the_host_is_not_counted_as_a_restart()
    {
        await using var rig = new SupervisorRig();
        var measured = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, subscriber) =>
        {
            if (instrument.Name == RestartCounter && ReferenceEquals(instrument.Meter.Scope, rig.Supervisor.Metrics))
            {
                subscriber.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => Interlocked.Increment(ref measured));
        listener.Start();
        await rig.StartAsync();
        await rig.PublishAsync(1);

        await rig.StopAsync().WaitAsync(HangGuard);

        Volatile.Read(ref measured).Should().Be(0);
    }
}
