using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolEndReportingTests
{
    private const string RestartCounter = "reeve_pool_restarts_total";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task The_restart_counter_is_published_on_the_meter_the_host_exports()
    {
        await using var rig = new SupervisorRig();
        var published = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, subscriber) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, rig.Supervisor.Metrics))
            {
                lock (published)
                {
                    published.Add($"{instrument.Meter.Name}/{instrument.Name}");
                }
            }
        };
        listener.Start();

        await rig.StartAsync();

        lock (published)
        {
            published.Should().Contain($"{PoolMeters.MeterName}/{RestartCounter}");
        }
    }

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
        message.Should().NotContain("stack line 5 ").And.NotContain("stack line 5" + Environment.NewLine);
        message.Should().NotContain("\n").And.NotContain("\r");
        message.Split(" | ").Count(line => line.Contains("stack line", StringComparison.Ordinal)).Should().Be(20);
    }

    [Fact]
    public async Task A_tail_longer_than_the_limit_keeps_its_newest_whole_lines()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);

        for (var number = 1; number <= 20; number++)
        {
            process.EmitOutput($"line {number:D2} " + new string('x', 300));
        }

        process.Exit(134);
        process.ClosePoolSide();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

        var message = rig.Logs.Entries.Single(entry => entry.Level == LogLevel.Error).Message;
        var shown = message[message.IndexOf("Last output:", StringComparison.Ordinal)..];
        shown.Length.Should().BeLessThanOrEqualTo(PoolCallLimits.MaxErrorMessageLength + "Last output: ".Length);
        message.Should().Contain("line 20 ").And.NotContain("line 01 ");
        foreach (var number in Enumerable.Range(1, 20).Where(number => message.Contains($"line {number:D2} ", StringComparison.Ordinal)))
        {
            message.Should().Contain($"line {number:D2} " + new string('x', 300));
        }
    }

    [Fact]
    public async Task A_line_longer_than_the_limit_is_left_out_and_counted()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);

        process.EmitOutput("before");
        process.EmitOutput("huge " + new string('y', PoolCallLimits.MaxErrorMessageLength));
        process.EmitOutput("after");
        process.Exit(134);
        process.ClosePoolSide();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

        var message = rig.Logs.Entries.Single(entry => entry.Level == LogLevel.Error).Message;
        message.Should().Contain("before").And.Contain("after").And.NotContain("huge").And.Contain("1 line too long to show");
    }

    [Fact]
    public async Task A_line_break_inside_a_pool_line_is_escaped_in_the_logged_tail()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);

        process.EmitOutput("first\nforged backend line");
        process.Exit(134);
        process.ClosePoolSide();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

        var message = rig.Logs.Entries.Single(entry => entry.Level == LogLevel.Error).Message;
        message.Should().Contain("first\\nforged backend line").And.NotContain("\n");
    }

    [Fact]
    public async Task A_pool_that_exits_during_the_handshake_while_the_backend_runs_is_logged_at_error()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(30));
        process.EmitOutput("could not start");

        process.Exit(3);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));

        var errors = rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Error).ToList();
        errors.Should().ContainSingle();
        errors[0].Message.Should().Contain("session end: none").And.Contain("asked to stop: False").And.Contain("exit code 3").And.Contain("could not start");
    }

    [Fact]
    public async Task A_backend_stop_during_the_handshake_logs_nothing_at_error_and_still_ends_the_process()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);

        await rig.StopAsync().WaitAsync(HangGuard);

        await process.Killed.WaitAsync(HangGuard);
        await process.Disposed.WaitAsync(HangGuard);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level == LogLevel.Error);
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
    public async Task A_pool_that_was_asked_to_stop_and_does_not_exit_is_killed_and_reported_as_asked_and_killed()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);
        var pool = await rig.ConnectAsync(process, answersShutdown: false);
        await rig.Supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None);

        var stopping = rig.StopAsync();
        await pool.ShutdownRequested.WaitAsync(HangGuard);
        await rig.AdvanceShutdownTimersUntilKilledAsync(process);
        await process.Killed.WaitAsync(HangGuard);
        await stopping.WaitAsync(HangGuard);

        rig.Logs.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Error && entry.Message.Contains("asked to stop: True") && entry.Message.Contains("killed: True"));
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
