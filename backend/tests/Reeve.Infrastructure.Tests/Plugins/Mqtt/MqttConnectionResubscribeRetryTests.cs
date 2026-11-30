using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions.Mqtt;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class MqttConnectionResubscribeRetryTests
{

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static MqttClientSubscribeResult SubscribeOk() =>
        new(0, Array.Empty<MqttClientSubscribeResultItem>(), string.Empty, Array.Empty<MqttUserProperty>());

    private static (MqttConnection connection, IMqttClient client, Func<Task> raiseConnected) Build(
        TimeProvider? time = null, ILogger? logger = null)
    {
        var client = Substitute.For<IMqttClient>();
        client.IsConnected.Returns(false);
        client.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<MqttClientConnectResult>(null!));

        Func<MqttClientConnectedEventArgs, Task>? connectedHandler = null;
        client.ConnectedAsync += Arg.Do<Func<MqttClientConnectedEventArgs, Task>>(h => connectedHandler = h);

        var connection = new MqttConnection(
            new MqttConnectionOptions(Role: "test", Host: "localhost"), replicaId: "replica-1", instanceId: Guid.NewGuid(),
            logger ?? NullLogger.Instance, client, HostTlsTrust.None, SoleLeader.Provider(), timeProvider: time);

        connectedHandler.Should().NotBeNull("the connection subscribes to ConnectedAsync in its constructor");
        return (connection, client, () => connectedHandler!(null!));
    }

    private static MqttSubscription Sub(string filter) =>
        new(filter, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, (_, _) => Task.CompletedTask);

    [Fact]
    public async Task A_subscribe_whose_suback_timed_out_is_applied_again_on_the_next_connect_loop_pass()
    {
        var time = new ParkingTime();
        var (connection, client, raiseConnected) = Build(time);
        await using var _ = connection;

        var attempts = 0;
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (++attempts == 1)
                {
                    return Task.FromException<MqttClientSubscribeResult>(new MqttCommunicationTimedOutException());
                }

                retried.TrySetResult();
                return Task.FromResult(SubscribeOk());
            });

        await connection.SubscribeAsync(Sub("frigate/events"), CancellationToken.None);
        attempts.Should().Be(0, "a subscribe registered while the link is down is deferred, not attempted");

        client.IsConnected.Returns(true);
        await raiseConnected();
        attempts.Should().Be(1);

        await connection.ConnectAsync(CancellationToken.None);

        await time.NextParkAsync();
        attempts.Should().Be(1, "the retry is not due before its delay has elapsed");
        time.Advance(MqttConnection.FirstSubscribeRetryDelay);

        await retried.Task.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_pass_where_every_subscribe_succeeded_is_not_repeated_by_the_loop()
    {
        var time = new ParkingTime();
        var (connection, client, raiseConnected) = Build(time);
        await using var _ = connection;

        var attempts = 0;
        client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => { attempts++; return Task.FromResult(SubscribeOk()); });

        await connection.SubscribeAsync(Sub("frigate/events"), CancellationToken.None);
        client.IsConnected.Returns(true);
        await raiseConnected();
        attempts.Should().Be(1);

        await connection.ConnectAsync(CancellationToken.None);

        await time.NextParkAsync();
        for (var pass = 0; pass < 3; pass++)
        {
            time.Advance(MqttConnection.MaxSubscribeRetryDelay);
            await time.NextParkAsync();
        }

        attempts.Should().Be(1);
    }

    private static MqttClientSubscribeResult SubscribeRefused(string wireFilter, MqttClientSubscribeResultCode code) =>
        new(0, [new MqttClientSubscribeResultItem(new MqttTopicFilter { Topic = wireFilter }, code)], string.Empty, Array.Empty<MqttUserProperty>());

    [Fact]
    public async Task A_subscribe_the_broker_refuses_fails_instead_of_passing_as_subscribed()
    {
        var (connection, client, _) = Build();
        await using var _ = connection;
        client.IsConnected.Returns(true);
        client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(SubscribeRefused("$share/reeve-test/zigbee2mqtt/+", MqttClientSubscribeResultCode.SharedSubscriptionsNotSupported)));

        var subscribe = () => connection.SubscribeAsync(
            new MqttSubscription("zigbee2mqtt/+", MqttReliability.AtLeastOnce, MqttConsumeMode.SharedAcrossReplicas, (_, _) => Task.CompletedTask),
            CancellationToken.None);

        (await subscribe.Should().ThrowAsync<Exception>())
            .Which.Message.Should().Contain("$share/reeve-test/zigbee2mqtt/+").And.Contain(nameof(MqttClientSubscribeResultCode.SharedSubscriptionsNotSupported));
    }

    [Fact]
    public async Task A_subscription_refused_on_connect_is_applied_again_on_the_next_connect_loop_pass()
    {
        var time = new ParkingTime();
        var (connection, client, raiseConnected) = Build(time);
        await using var _ = connection;

        var attempts = 0;
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (++attempts == 1)
                {
                    return Task.FromResult(SubscribeRefused("frigate/events", MqttClientSubscribeResultCode.NotAuthorized));
                }

                retried.TrySetResult();
                return Task.FromResult(SubscribeOk());
            });

        await connection.SubscribeAsync(Sub("frigate/events"), CancellationToken.None);
        client.IsConnected.Returns(true);
        await raiseConnected();
        attempts.Should().Be(1);

        await connection.ConnectAsync(CancellationToken.None);

        await time.NextParkAsync();
        attempts.Should().Be(1, "the retry is not due before its delay has elapsed");
        time.Advance(MqttConnection.FirstSubscribeRetryDelay);

        await retried.Task.WaitAsync(Bound);
    }

    [Fact]
    public async Task Only_the_refused_filter_is_sent_again_and_only_once_its_retry_is_due()
    {
        var time = new ManualTime();
        var (connection, client, raiseConnected) = Build(time);
        await using var _ = connection;
        var sent = RecordSubscribes(client, refuse: "cameras/+/events");

        await connection.SubscribeAsync(Sub("frigate/events"), CancellationToken.None);
        await connection.SubscribeAsync(Sub("cameras/+/events"), CancellationToken.None);
        client.IsConnected.Returns(true);
        await raiseConnected();
        sent.Clear();

        time.Advance(MqttConnection.FirstSubscribeRetryDelay - TimeSpan.FromSeconds(1));
        await connection.RetryDueSubscriptionsAsync(CancellationToken.None);
        sent.Should().BeEmpty("the refused filter's retry is not due yet");

        time.Advance(TimeSpan.FromSeconds(1));
        await connection.RetryDueSubscriptionsAsync(CancellationToken.None);
        sent.Should().Equal(["cameras/+/events"], "the accepted subscription is not re-sent with the refused one");
    }

    [Fact]
    public async Task A_retry_falls_due_on_elapsed_time_after_the_wall_clock_steps_back()
    {
        var time = new ManualTime();
        var (connection, client, raiseConnected) = Build(time);
        await using var _ = connection;
        var sent = RecordSubscribes(client, refuse: "cameras/+/events");
        await connection.SubscribeAsync(Sub("cameras/+/events"), CancellationToken.None);
        client.IsConnected.Returns(true);
        await raiseConnected();
        sent.Clear();

        time.StepWallClock(-TimeSpan.FromDays(190));
        time.Advance(MqttConnection.FirstSubscribeRetryDelay);
        await connection.RetryDueSubscriptionsAsync(CancellationToken.None);

        sent.Should().Equal(["cameras/+/events"], "the retry's delay has elapsed however the wall clock moved");
    }

    [Fact]
    public async Task A_standing_refusal_is_retried_with_a_doubling_delay_capped_at_five_minutes()
    {
        var time = new ManualTime();
        var (connection, client, raiseConnected) = Build(time);
        await using var _ = connection;
        var sent = RecordSubscribes(client, refuse: "frigate/events");
        await connection.SubscribeAsync(Sub("frigate/events"), CancellationToken.None);
        client.IsConnected.Returns(true);
        await raiseConnected();

        var attempts = new List<DateTimeOffset> { time.GetUtcNow() };
        var start = time.GetUtcNow();
        while (attempts.Count < 10)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            var before = sent.Count;
            await connection.RetryDueSubscriptionsAsync(CancellationToken.None);
            if (sent.Count > before)
            {
                attempts.Add(time.GetUtcNow());
            }

            (time.GetUtcNow() - start).Should().BeLessThan(TimeSpan.FromHours(1));
        }

        attempts.Zip(attempts.Skip(1), (a, b) => (b - a).TotalSeconds)
            .Should().Equal([5d, 10d, 20d, 40d, 80d, 160d, 300d, 300d, 300d]);
    }

    [Fact]
    public async Task Each_refused_attempt_is_logged_once_at_warning_without_a_stack_trace()
    {
        var time = new ManualTime();
        var logger = new RecordingLogger();
        var (connection, client, raiseConnected) = Build(time, logger);
        await using var _ = connection;
        RecordSubscribes(client, refuse: "frigate/events");
        await connection.SubscribeAsync(Sub("frigate/events"), CancellationToken.None);
        client.IsConnected.Returns(true);
        await raiseConnected();

        for (var second = 0; second < 40; second++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await connection.RetryDueSubscriptionsAsync(CancellationToken.None);
        }

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToArray();
        warnings.Should().HaveCount(4);
        warnings.Should().NotBeEmpty().And.AllSatisfy(w => w.Exception.Should().BeNull());
        warnings.Should().NotBeEmpty().And.AllSatisfy(w => w.Message.Should().Contain("frigate/events").And.Contain(nameof(MqttClientSubscribeResultCode.NotAuthorized)));
    }

    [Fact]
    public async Task A_subscription_accepted_on_retry_is_not_sent_again()
    {
        var time = new ManualTime();
        var (connection, client, raiseConnected) = Build(time);
        await using var _ = connection;
        var refusing = true;
        var sent = new List<string>();
        client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var filter = call.Arg<MqttClientSubscribeOptions>().TopicFilters[0].Topic;
                sent.Add(filter);
                return Task.FromResult(refusing ? SubscribeRefused(filter, MqttClientSubscribeResultCode.NotAuthorized) : SubscribeOk());
            });
        await connection.SubscribeAsync(Sub("frigate/events"), CancellationToken.None);
        client.IsConnected.Returns(true);
        await raiseConnected();

        refusing = false;
        time.Advance(MqttConnection.FirstSubscribeRetryDelay);
        await connection.RetryDueSubscriptionsAsync(CancellationToken.None);
        time.Advance(MqttConnection.MaxSubscribeRetryDelay);
        await connection.RetryDueSubscriptionsAsync(CancellationToken.None);

        sent.Should().HaveCount(2);
    }

    private static List<string> RecordSubscribes(IMqttClient client, string refuse)
    {
        var sent = new List<string>();
        client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var filter = call.Arg<MqttClientSubscribeOptions>().TopicFilters[0].Topic;
                sent.Add(filter);
                return Task.FromResult(filter == refuse ? SubscribeRefused(filter, MqttClientSubscribeResultCode.NotAuthorized) : SubscribeOk());
            });
        return sent;
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset now = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);
        private long timestamp;
        private TimeSpan wallOffset;

        public override DateTimeOffset GetUtcNow() => now + wallOffset;
        public override long GetTimestamp() => timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan by) { now += by; timestamp += by.Ticks; }

        public void StepWallClock(TimeSpan by) => wallOffset += by;
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<(LogLevel Level, string Message, Exception? Exception)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Entries
        {
            get { lock (entries) return entries.ToArray(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (entries) entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    private sealed class ParkingTime : FakeTimeProvider
    {
        private readonly SemaphoreSlim parks = new(0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            parks.Release();
            return timer;
        }

        public async Task NextParkAsync()
        {
            (await parks.WaitAsync(Bound)).Should().BeTrue("the connect loop never parked on its idle timer");
        }
    }
}
