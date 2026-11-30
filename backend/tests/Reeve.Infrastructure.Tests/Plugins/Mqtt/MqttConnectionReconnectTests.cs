using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions.Mqtt;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class MqttConnectionReconnectTests
{

    [Fact]
    public async Task Refused_connack_retries_with_growing_capped_backoff()
    {
        var time = new ManualTimers();
        var (connection, client, _) = Build(time);
        await using var _ = connection;
        client.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Refused()));

        await connection.ConnectAsync(CancellationToken.None);
        var delays = await CollectRetriesAsync(time, client, 9);

        delays.Should().HaveCount(8);
        InRange(delays[0], 5, 10);
        InRange(delays[1], 10, 15);
        InRange(delays[2], 20, 25);
        InRange(delays[3], 40, 45);
        delays.Skip(4).Should().NotBeEmpty().And.AllSatisfy(delay => InRange(delay, 60, 65));
    }

    [Fact]
    public async Task Immediate_disconnects_keep_increasing_backoff()
    {
        var time = new ManualTimers();
        var (connection, client, raiseDisconnected) = Build(time);
        await using var _ = connection;
        client.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                client.IsConnected.Returns(false);
                raiseDisconnected().GetAwaiter().GetResult();
                return Task.FromResult(new MqttClientConnectResult());
            });

        await connection.ConnectAsync(CancellationToken.None);
        var delays = await CollectRetriesAsync(time, client, 4);

        InRange(delays[0], 5, 10);
        InRange(delays[1], 10, 15);
        InRange(delays[2], 20, 25);
    }

    [Fact]
    public async Task Stable_connection_resets_backoff_before_a_later_drop()
    {
        var time = new ManualTimers();
        var logger = new CapturingLogger();
        var (connection, client, raiseDisconnected) = Build(time, logger);
        await using var _ = connection;
        var connects = 0;
        client.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                connects++;
                client.IsConnected.Returns(connects >= 2);
                return Task.FromResult(connects == 1 ? Refused() : new MqttClientConnectResult());
            });

        await connection.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => connects == 1);
        await WaitUntilAsync(() => time.NextDue is not null);
        time.AdvanceNextTimer();
        await WaitUntilAsync(() => connects == 2);
        await WaitUntilAsync(() => time.IdleWaiting);
        time.Advance(TimeSpan.FromSeconds(31));
        client.IsConnected.Returns(false);
        await raiseDisconnected();
        await WaitUntilAsync(() => connects == 3);
        time.NextDue.Should().BeNull("a drop after the stability window reconnects immediately");
        logger.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task Drop_before_stability_window_does_not_reset_backoff()
    {
        var time = new ManualTimers();
        var (connection, client, raiseDisconnected) = Build(time);
        await using var _ = connection;
        var connects = 0;
        client.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                connects++;
                client.IsConnected.Returns(connects >= 2);
                return Task.FromResult(connects == 1 ? Refused() : new MqttClientConnectResult());
            });

        await connection.ConnectAsync(CancellationToken.None);
        await WaitUntilAsync(() => connects == 1);
        await WaitUntilAsync(() => time.NextDue is not null);
        time.AdvanceNextTimer();
        await WaitUntilAsync(() => connects == 2);
        await WaitUntilAsync(() => time.IdleWaiting);
        time.Advance(TimeSpan.FromSeconds(29));
        client.IsConnected.Returns(false);
        await raiseDisconnected();
        var delays = await CollectRetriesAsync(time, client, 2);

        InRange(delays[0], 10, 15);
    }

    private static (MqttConnection Connection, IMqttClient Client, Func<Task> RaiseDisconnected) Build(
        TimeProvider time, ILogger? logger = null)
    {
        var client = Substitute.For<IMqttClient>();
        client.IsConnected.Returns(false);
        Func<MqttClientDisconnectedEventArgs, Task>? disconnected = null;
        client.DisconnectedAsync += Arg.Do<Func<MqttClientDisconnectedEventArgs, Task>>(handler => disconnected = handler);
        var connection = new MqttConnection(new MqttConnectionOptions(Role: "reconnect-test", Host: "localhost"),
            "replica", Guid.NewGuid(), logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            client, HostTlsTrust.None, SoleLeader.Provider(), timeProvider: time);
        return (connection, client, () => disconnected!(new MqttClientDisconnectedEventArgs(true, null!,
            MqttClientDisconnectReason.NormalDisconnection, null!, [], null!)));
    }

    private static MqttClientConnectResult Refused() => new()
    {
        ResultCode = MqttClientConnectResultCode.NotAuthorized,
        ReasonString = "not authorised"
    };

    private static void InRange(TimeSpan actual, double minimumSeconds, double maximumSeconds)
    {
        actual.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(minimumSeconds))
            .And.BeLessThan(TimeSpan.FromSeconds(maximumSeconds));
    }

    private static async Task<List<TimeSpan>> CollectRetriesAsync(ManualTimers time, IMqttClient client, int connectCount)
    {
        var delays = new List<TimeSpan>();
        for (var target = 1; target < connectCount; target++)
        {
            await WaitUntilAsync(() => time.NextDue is not null);
            var due = time.NextDue!.Value;
            delays.Add(due);
            time.AdvanceNextTimer();
            await WaitUntilAsync(() => client.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IMqttClient.ConnectAsync)) >= target + 1);
        }

        return delays;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        try { await Spin.UntilAsync(condition, TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { }
        condition().Should().BeTrue("the reconnect loop should reach the requested state");
    }

    private sealed class ManualTimers : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset now = new(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public override long GetTimestamp() { lock (gate) return now.UtcTicks; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public bool IdleWaiting { get { lock (gate) return timers.Any(timer => timer.Due is not null && timer.IsIdleWait); } }
        public TimeSpan? NextDue { get { lock (gate) return timers.Where(timer => timer.Due is not null && !timer.IsIdleWait).Select(timer => timer.Due).Min(); } }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime, period);
            lock (gate) timers.Add(timer);
            return timer;
        }

        public void AdvanceNextTimer()
        {
            lock (gate)
            {
                var timer = timers.Where(candidate => candidate.Due is not null && !candidate.IsIdleWait).MinBy(candidate => candidate.Due)!;
                now += timer.Due!.Value;
                timer.Fire();
            }
        }

        public void Advance(TimeSpan duration) { lock (gate) now += duration; }

        private sealed class ManualTimer(ManualTimers owner, TimerCallback callback, object? state, TimeSpan due, TimeSpan period) : ITimer
        {
            private TimeSpan? dueTime = due;
            public bool IsIdleWait => state is CancellationTokenSource;
            public TimeSpan? Due { get { lock (owner.gate) return dueTime; } }
            public bool Change(TimeSpan newDue, TimeSpan newPeriod)
            {
                lock (owner.gate)
                {
                    dueTime = newDue == Timeout.InfiniteTimeSpan ? null : newDue;
                    return true;
                }
            }
            public void Fire()
            {
                lock (owner.gate)
                {
                    dueTime = period == Timeout.InfiniteTimeSpan ? null : period;
                    callback(state);
                }
            }
            public void Dispose() { lock (owner.gate) dueTime = null; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
