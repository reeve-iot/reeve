using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Plugins.Cluster;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class MqttConnectionLeaderAvailabilityTests
{
    private const string Role = "ha-mqtt-discovery";
    private const string StatusTopic = "homeassistant/status";
    private const string LeaderKey = "MqttStatus_localhost:1883_" + StatusTopic + "_Leader";
    private static MqttConnectionOptions StatusOptions() => new(
        Role: Role,
        Will: new MqttWill(StatusTopic, "offline", MqttReliability.AtLeastOnce, Retain: true),
        Birth: new MqttBirth(StatusTopic, "online", MqttReliability.AtLeastOnce, Retain: true),
        Host: "localhost",
        Port: 1883);

    [Fact]
    public async Task A_winner_connects_with_the_offline_will_and_publishes_online()
    {
        await using var rig = new MutexRig();
        await using var leader = new Replica("A", rig, rig.Provider);

        await leader.StartAsync();

        var connect = leader.Connects.Single();
        connect.WillTopic.Should().Be(StatusTopic);
        connect.WillPayload.Should().Equal("offline"u8.ToArray());
        connect.WillRetain.Should().BeTrue();
        leader.Log.Should().Equal("A:connect+will", "A:publish:online");
        rig.Slots.ValidRows(LeaderKey).Should().Be(1);
    }

    [Fact]
    public async Task A_loser_connects_without_the_will_and_publishes_nothing()
    {
        await using var rig = new MutexRig();
        await rig.AcquireAsync(LeaderKey);
        await using var peer = new Replica("B", rig, rig.Provider);

        await peer.StartAsync();

        peer.Connects.Single().WillTopic.Should().BeNull("a peer losing its link must not flip the shared topic offline");
        peer.Log.Should().Equal("B:connect");
    }

    [Fact]
    public async Task A_late_winner_reconnects_with_the_will_and_reasserts_online()
    {
        await using var rig = new MutexRig(phase: ReplicaPhase.Fencing);
        await using var replica = new Replica("A", rig, rig.Provider);
        await replica.StartAsync();
        replica.Log.Should().Equal("A:connect");

        rig.Phase.Set(ReplicaPhase.Serving);
        replica.Connection.WakeLoop();
        await replica.WaitForConnectsAsync(2);

        replica.Connects[1].WillTopic.Should().Be(StatusTopic);
        replica.Log.Should().Equal("A:connect", "A:disconnect", "A:connect+will", "A:publish:online");
    }

    [Fact]
    public async Task A_loser_that_keeps_losing_stays_connected_and_silent()
    {
        await using var rig = new MutexRig();
        await rig.AcquireAsync(LeaderKey);
        await using var peer = new Replica("B", rig, rig.Provider);
        await peer.StartAsync();

        for (var pass = 0; pass < 3; pass++)
        {
            var before = rig.Slots.Acquires.Count;
            peer.Connection.WakeLoop();
            await Replica.WaitUntilAsync(() => rig.Slots.Acquires.Count > before);
        }

        peer.Log.Should().Equal("B:connect");
    }

    [Fact]
    public async Task A_clean_stop_publishes_offline_disconnects_and_then_releases()
    {
        await using var rig = new MutexRig();
        var leader = new Replica("A", rig, rig.Provider);
        await leader.StartAsync();

        await leader.DisposeAsync();

        leader.Log.Should().Equal("A:connect+will", "A:publish:online", "A:publish:offline", "A:disconnect");
        leader.HeldAt.Should().Equal(new[] { ("publish:offline", 1), ("disconnect", 1) }, "the slot is released only after the offline and the DISCONNECT");
        rig.Slots.ValidRows(LeaderKey).Should().Be(0, "the stop hands the topic over");
    }

    [Fact]
    public async Task A_loser_publishes_nothing_on_a_clean_stop()
    {
        await using var rig = new MutexRig();
        await rig.AcquireAsync(LeaderKey);
        var peer = new Replica("B", rig, rig.Provider);
        await peer.StartAsync();

        await peer.DisposeAsync();

        peer.Log.Should().Equal("B:connect", "B:disconnect");
        rig.Slots.Releases.Should().BeEmpty("the peer never held the key");
        rig.Slots.ValidRows(LeaderKey).Should().Be(1, "the holder is untouched");
    }

    [Theory]
    [InlineData(ReplicaPhase.Fencing)]
    [InlineData(ReplicaPhase.Fenced)]
    [InlineData(ReplicaPhase.Draining)]
    public async Task A_leader_that_loses_leadership_publishes_offline_and_comes_back_without_the_will(ReplicaPhase phase)
    {
        await using var rig = new MutexRig();
        await using var leader = new Replica("A", rig, rig.Provider);
        await leader.StartAsync();

        rig.Phase.Set(phase);
        await leader.WaitForConnectsAsync(2);

        leader.Log.Should().Equal("A:connect+will", "A:publish:online", "A:publish:offline", "A:disconnect", "A:connect");
        leader.HeldAt.Should().Equal(new[] { ("publish:offline", 1), ("disconnect", 1) });
        rig.Slots.ValidRows(LeaderKey).Should().Be(0, "a replica that is not serving does not hold the topic");
        leader.Connects[1].WillTopic.Should().BeNull();
    }

    [Fact]
    public async Task A_leader_whose_slot_ended_publishes_offline()
    {
        await using var rig = new MutexRig();
        await using var leader = new Replica("A", rig, rig.Provider);
        await leader.StartAsync();
        rig.Slots.RenewScript = (_, _) => Task.FromResult(SlotRenewResult.Ended);

        await rig.TickAsync();
        await leader.WaitForConnectsAsync(2);

        leader.Log.Should().Equal(
            "A:connect+will", "A:publish:online", "A:publish:offline", "A:disconnect", "A:connect+will", "A:publish:online");
    }

    [Fact]
    public async Task A_leader_change_reasserts_online()
    {
        await using var rig = new MutexRig();
        var log = new ConcurrentQueue<string>();
        var peerReplica = new PeerReplica(rig);
        await using var a = new Replica("A", rig, rig.Provider, log);
        await using var b = new Replica("B", rig, peerReplica.Provider, log);
        await a.StartAsync();
        await b.StartAsync();

        rig.Phase.Set(ReplicaPhase.Fencing);
        await Replica.WaitUntilAsync(() => rig.Slots.ValidRows(LeaderKey) == 0);
        b.Connection.WakeLoop();
        await b.WaitForConnectsAsync(2);

        b.Connects[1].WillTopic.Should().Be(StatusTopic);
        log.Where(entry => entry is "A:publish:offline" or "B:publish:online").Should().Equal("A:publish:offline", "B:publish:online");
        log.Should().NotContain("B:publish:offline");
    }

    [Fact]
    public async Task A_dropped_leader_releases_and_reacquires_on_reconnect()
    {
        await using var rig = new MutexRig();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero));
        await using var leader = new Replica("A", rig, rig.Provider, clock: clock);
        await leader.StartAsync();

        await leader.DropLinkAsync();
        await Replica.WaitUntilAsync(() => rig.Slots.ValidRows(LeaderKey) == 0);
        await Replica.WaitUntilAsync(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            return leader.Connects.Count == 2;
        });

        leader.Log.Should().Equal("A:connect+will", "A:publish:online", "A:connect+will", "A:publish:online");
        rig.Slots.ValidRows(LeaderKey).Should().Be(1);
    }

    [Fact]
    public async Task A_refused_connect_releases_the_mutex()
    {
        await using var rig = new MutexRig();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero));
        await using var replica = new Replica("A", rig, rig.Provider, clock: clock, refuseConnects: true);

        await replica.StartAsync(waitForConnect: false);
        await Replica.WaitUntilAsync(() => rig.Slots.Releases.Count > 0);

        rig.Slots.ValidRows(LeaderKey).Should().Be(0, "a leader without a link would keep every peer from speaking for the topic");
    }

    [Fact]
    public async Task A_leader_watches_its_status_topic_after_the_birth()
    {
        await using var rig = new MutexRig();
        await using var leader = new Replica("A", rig, rig.Provider);

        await leader.StartAsync();

        leader.Calls.Should().Equal("publish:online", "watch");
    }

    [Fact]
    public async Task A_leader_that_sees_the_will_payload_publishes_online_again()
    {
        await using var rig = new MutexRig();
        await using var leader = new Replica("A", rig, rig.Provider);
        await leader.StartAsync();

        await leader.DeliverAsync("offline");

        await Replica.WaitUntilAsync(() => leader.Log.Count(entry => entry == "A:publish:online") == 2);
        leader.Log.Should().Equal("A:connect+will", "A:publish:online", "A:publish:online");
    }

    [Fact]
    public async Task A_leader_does_not_answer_the_online_payload_or_another_topic()
    {
        await using var rig = new MutexRig();
        await using var leader = new Replica("A", rig, rig.Provider);
        await leader.StartAsync();

        await leader.DeliverAsync("online");
        await leader.DeliverAsync("offline", topic: "another/topic");
        await leader.SettleAsync();

        leader.Log.Should().Equal("A:connect+will", "A:publish:online");
    }

    [Fact]
    public async Task A_late_will_of_the_old_leader_is_answered_by_the_new_one()
    {
        await using var rig = new MutexRig();
        var log = new ConcurrentQueue<string>();
        var peerReplica = new PeerReplica(rig);
        await using var a = new Replica("A", rig, rig.Provider, log);
        await using var b = new Replica("B", rig, peerReplica.Provider, log);
        await a.StartAsync();
        await b.StartAsync();
        rig.Phase.Set(ReplicaPhase.Fencing);
        await Replica.WaitUntilAsync(() => rig.Slots.ValidRows(LeaderKey) == 0);
        b.Connection.WakeLoop();
        await b.WaitForConnectsAsync(2);

        await b.DeliverAsync("offline");

        await Replica.WaitUntilAsync(() => log.Count(entry => entry == "B:publish:online") == 2);
        log.Where(entry => entry is "A:publish:offline" or "B:publish:online").Should().Equal("A:publish:offline", "B:publish:online", "B:publish:online");
    }

    [Fact]
    public async Task A_loser_that_sees_the_will_payload_publishes_nothing()
    {
        await using var rig = new MutexRig();
        await rig.AcquireAsync(LeaderKey);
        await using var peer = new Replica("B", rig, rig.Provider);
        await peer.StartAsync();

        await peer.DeliverAsync("offline");
        await peer.SettleAsync();

        peer.Log.Should().Equal("B:connect");
        peer.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_leaders_own_step_down_does_not_reassert()
    {
        await using var rig = new MutexRig();
        await using var leader = new Replica("A", rig, rig.Provider, echoOwnPublishes: true);
        await leader.StartAsync();

        rig.Phase.Set(ReplicaPhase.Fencing);
        await leader.WaitForConnectsAsync(2);
        await leader.SettleAsync();

        leader.Log.Should().Equal("A:connect+will", "A:publish:online", "A:publish:offline", "A:disconnect", "A:connect");
    }

    [Fact]
    public async Task A_clean_stop_does_not_answer_its_own_offline()
    {
        await using var rig = new MutexRig();
        var leader = new Replica("A", rig, rig.Provider, echoOwnPublishes: true);
        await leader.StartAsync();

        await leader.DisposeAsync();
        await leader.SettleAsync();

        leader.Log.Should().Equal("A:connect+will", "A:publish:online", "A:publish:offline", "A:disconnect");
    }

    [Fact]
    public async Task A_stale_leader_does_not_reassert()
    {
        await using var rig = new MutexRig();
        var provider = new RecordingProvider(rig.Provider);
        await using var leader = new Replica("A", rig, provider);
        var watching = leader.HoldTheWatch();
        await leader.StartAsync(waitForConnect: false);
        await watching.Reached.Task.WaitAsync(MutexRig.Bound);

        rig.Phase.Set(ReplicaPhase.Fencing);
        await MutexRig.LostAsync(provider.Acquired.Single());
        await leader.DeliverAsync("offline");
        await leader.SettleAsync();
        watching.Release.SetResult();
        await leader.WaitForConnectsAsync(2);

        leader.Log.Should().Equal("A:connect+will", "A:publish:online", "A:publish:offline", "A:disconnect", "A:connect");
    }

    [Fact]
    public async Task A_step_down_whose_disconnect_fails_keeps_the_mutex_until_the_link_is_down()
    {
        await using var rig = new MutexRig();
        await using var leader = new Replica("A", rig, rig.Provider);
        await leader.StartAsync();
        leader.DisconnectsFail = true;

        rig.Phase.Set(ReplicaPhase.Fencing);
        await Replica.WaitUntilAsync(() => leader.Log.Contains("A:disconnect!"));
        await leader.PassesDoneAsync();

        rig.Slots.ValidRows(LeaderKey).Should().Be(1, "a connection that still carries the Will must not lose the mutex");
        leader.DisconnectsFail = false;
        leader.Connection.WakeLoop();
        await leader.WaitForConnectsAsync(2);

        rig.Slots.ValidRows(LeaderKey).Should().Be(0);
        leader.Log.Should().Equal("A:connect+will", "A:publish:online", "A:publish:offline", "A:disconnect!", "A:disconnect", "A:connect");
    }

    [Fact]
    public async Task A_step_down_whose_disconnect_keeps_failing_warns_once_and_then_stays_quiet()
    {
        await using var rig = new MutexRig();
        var logger = new LineLogger();
        await using var leader = new Replica("A", rig, rig.Provider, logger: logger);
        await leader.StartAsync();
        leader.DisconnectsFail = true;

        rig.Phase.Set(ReplicaPhase.Fencing);
        for (var pass = 0; pass < 3; pass++)
        {
            var before = leader.Log.Count(entry => entry == "A:disconnect!");
            leader.Connection.WakeLoop();
            await Replica.WaitUntilAsync(() => leader.Log.Count(entry => entry == "A:disconnect!") > before);
        }

        logger.Count(LogLevel.Information, "lost the availability leadership").Should().Be(1);
        logger.Count(LogLevel.Warning, "would not close").Should().Be(1);
        logger.Count(LogLevel.Debug, "").Should().BeGreaterThan(0, "the later passes are still written, quietly");
    }

    [Fact]
    public async Task A_plugin_unsubscribing_the_status_topic_does_not_blind_the_leader()
    {
        await using var rig = new MutexRig();
        await using var leader = new Replica("A", rig, rig.Provider);
        await leader.StartAsync();
        await leader.Connection.SubscribeAsync(
            new MqttSubscription(StatusTopic, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, (_, _) => Task.CompletedTask),
            CancellationToken.None);

        await leader.Connection.UnsubscribeAsync(StatusTopic, CancellationToken.None);
        await leader.DeliverAsync("offline");

        await Replica.WaitUntilAsync(() => leader.Log.Count(entry => entry == "A:publish:online") == 2);
        leader.Calls.Should().NotContain("unwatch", "the broker subscription is the leader's watch as well");
    }

    [Fact]
    public async Task A_plugin_unsubscribing_another_topic_still_reaches_the_broker()
    {
        await using var rig = new MutexRig();
        await using var leader = new Replica("A", rig, rig.Provider);
        await leader.StartAsync();
        await leader.Connection.SubscribeAsync(
            new MqttSubscription("other/topic", MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, (_, _) => Task.CompletedTask),
            CancellationToken.None);

        await leader.Connection.UnsubscribeAsync("other/topic", CancellationToken.None);

        leader.Unsubscribed.Should().Equal("other/topic");
    }

    [Fact]
    public void A_birth_equal_to_the_will_is_refused()
    {
        var options = new MqttConnectionOptions(
            Role: Role,
            Will: new MqttWill(StatusTopic, "online"),
            Birth: new MqttBirth(StatusTopic, "online"));

        var act = () => new MqttConnection(
            options, "A", Guid.NewGuid(), NullLogger.Instance, Substitute.For<IMqttClient>(), HostTlsTrust.None, SoleLeader.Provider());

        act.Should().Throw<ArgumentException>().WithMessage("*same payload*");
    }

    [Fact]
    public async Task A_takeover_whose_disconnect_fails_is_retried_and_does_not_leave_a_leader_without_the_will()
    {
        await using var rig = new MutexRig();
        var holder = await rig.AcquireAsync(LeaderKey);
        await using var peer = new Replica("B", rig, rig.Provider);
        await peer.StartAsync();
        peer.DisconnectsFail = true;

        await holder.DisposeAsync();
        peer.Connection.WakeLoop();
        await Replica.WaitUntilAsync(() => peer.Log.Contains("B:disconnect!"));
        peer.DisconnectsFail = false;
        peer.Connection.WakeLoop();
        await peer.WaitForConnectsAsync(2);

        peer.Connects[1].WillTopic.Should().Be(StatusTopic);
        peer.Log.Should().Equal("B:connect", "B:disconnect!", "B:disconnect", "B:connect+will", "B:publish:online");
    }

    [Fact]
    public async Task Instances_on_different_brokers_that_share_a_status_topic_each_get_a_voice()
    {
        await using var rig = new MutexRig();
        await using var local = new Replica("A", rig, rig.Provider);
        await using var remote = new Replica("B", rig, rig.Provider, options: StatusOptions() with { Host = "other-broker", Port = 1884 });

        await local.StartAsync();
        await remote.StartAsync();

        local.Log.Should().Equal("A:connect+will", "A:publish:online");
        remote.Log.Should().Equal("B:connect+will", "B:publish:online");
    }

    private sealed class Replica : IAsyncDisposable
    {
        private readonly string name;
        private readonly ConcurrentQueue<string> log;
        private readonly ConcurrentQueue<MqttClientOptions> connects = new();
        private readonly ConcurrentQueue<(string What, int Held)> heldAt = new();
        private readonly ConcurrentQueue<string> calls = new();
        private readonly ConcurrentQueue<string> unsubscribed = new();
        private readonly IMqttClient client = Substitute.For<IMqttClient>();
        private Func<MqttClientConnectedEventArgs, Task>? connected;
        private Func<MqttClientDisconnectedEventArgs, Task>? disconnected;
        private Func<MqttApplicationMessageReceivedEventArgs, Task>? received;
        private WatchHold? hold;
        private volatile bool up;
        private volatile bool watching;

        public Replica(
            string name, MutexRig rig, IClusterMutexProvider provider, ConcurrentQueue<string>? log = null, TimeProvider? clock = null, bool refuseConnects = false,
            MqttConnectionOptions? options = null, bool echoOwnPublishes = false, ILogger? logger = null)
        {
            this.name = name;
            this.log = log ?? new ConcurrentQueue<string>();
            client.IsConnected.Returns(_ => up);
            client.ConnectedAsync += Arg.Do<Func<MqttClientConnectedEventArgs, Task>>(handler => connected = handler);
            client.DisconnectedAsync += Arg.Do<Func<MqttClientDisconnectedEventArgs, Task>>(handler => disconnected = handler);
            client.ApplicationMessageReceivedAsync += Arg.Do<Func<MqttApplicationMessageReceivedEventArgs, Task>>(handler => received = handler);
            client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    if (call.Arg<MqttClientSubscribeOptions>().TopicFilters.Any(filter => filter.Topic == StatusTopic))
                    {
                        calls.Enqueue("watch");
                        watching = true;
                        if (hold is { } held)
                        {
                            held.Reached.TrySetResult();
                            await held.Release.Task.WaitAsync(MutexRig.Bound);
                        }
                    }

                    return new MqttClientSubscribeResult(0, Array.Empty<MqttClientSubscribeResultItem>(), string.Empty, Array.Empty<MqttUserProperty>());
                });
            client.UnsubscribeAsync(Arg.Any<MqttClientUnsubscribeOptions>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    foreach (var filter in call.Arg<MqttClientUnsubscribeOptions>().TopicFilters)
                    {
                        unsubscribed.Enqueue(filter);
                        if (filter == StatusTopic)
                        {
                            calls.Enqueue("unwatch");
                        }
                    }

                    return Task.FromResult(new MqttClientUnsubscribeResult(0, Array.Empty<MqttClientUnsubscribeResultItem>(), string.Empty, Array.Empty<MqttUserProperty>()));
                });
            client.PublishAsync(Arg.Any<MqttApplicationMessage>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    var message = call.Arg<MqttApplicationMessage>();
                    var what = $"publish:{message.ConvertPayloadToString()}";
                    Record(what);
                    calls.Enqueue(what);
                    if (what != "publish:online")
                    {
                        heldAt.Enqueue((what, rig.Slots.ValidRows(LeaderKey)));
                    }

                    if (echoOwnPublishes && watching)
                    {
                        await DeliverAsync(message.ConvertPayloadToString());
                    }

                    return new MqttClientPublishResult(null, MqttClientPublishReasonCode.Success, string.Empty, Array.Empty<MqttUserProperty>());
                });
            client.DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    if (DisconnectsFail)
                    {
                        Record("disconnect!");
                        return Task.CompletedTask;
                    }

                    up = false;
                    watching = false;
                    Record("disconnect");
                    heldAt.Enqueue(("disconnect", rig.Slots.ValidRows(LeaderKey)));
                    return Task.CompletedTask;
                });
            client.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    var connectOptions = call.Arg<MqttClientOptions>();
                    if (refuseConnects)
                    {
                        return new MqttClientConnectResult { ResultCode = MqttClientConnectResultCode.NotAuthorized };
                    }

                    up = true;
                    watching = false;
                    Record(connectOptions.WillTopic is null ? "connect" : "connect+will");
                    await connected!(null!);
                    connects.Enqueue(connectOptions);
                    return new MqttClientConnectResult();
                });

            Connection = new MqttConnection(
                options ?? StatusOptions(), replicaId: name, instanceId: Guid.NewGuid(), logger ?? NullLogger.Instance, client, HostTlsTrust.None,
                provider, clock);
        }

        public MqttConnection Connection { get; }

        public IReadOnlyList<string> Log => log.Where(entry => entry.StartsWith(name + ":", StringComparison.Ordinal)).ToList();

        public IReadOnlyList<MqttClientOptions> Connects => connects.ToList();

        public IReadOnlyList<string> Calls => calls.ToList();

        public IReadOnlyList<string> Unsubscribed => unsubscribed.ToList();

        public volatile bool DisconnectsFail;

        public WatchHold HoldTheWatch() => hold = new WatchHold();

        public Task DeliverAsync(string payload, string topic = StatusTopic)
        {
            var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).WithRetainFlag(true).Build();
            return received!(new MqttApplicationMessageReceivedEventArgs("broker", message, new MqttPublishPacket(), (_, _) => Task.CompletedTask));
        }

        public Task SettleAsync() => Spin.UntilAsync(() => Connection.AnswersIdle, MutexRig.Bound);

        public Task PassesDoneAsync()
        {
            var started = Connection.LeadershipPassesStarted;
            return Spin.UntilAsync(() => Connection.LeadershipPassesFinished >= started, MutexRig.Bound);
        }

        public sealed class WatchHold
        {
            public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public IReadOnlyList<(string What, int Held)> HeldAt => heldAt.ToList();

        public async Task StartAsync(bool waitForConnect = true)
        {
            await Connection.ConnectAsync(CancellationToken.None);
            if (waitForConnect)
            {
                await WaitForConnectsAsync(1);
            }
        }

        public Task WaitForConnectsAsync(int count) => WaitUntilAsync(() => connects.Count >= count);

        public async Task DropLinkAsync()
        {
            up = false;
            await disconnected!(new MqttClientDisconnectedEventArgs(true, null!, MqttClientDisconnectReason.NormalDisconnection, null!, [], null!));
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();

        public static Task WaitUntilAsync(Func<bool> condition) => Spin.UntilAsync(condition, MutexRig.Bound);

        private void Record(string what) => log.Enqueue($"{name}:{what}");
    }

    private sealed class RecordingProvider(IClusterMutexProvider inner) : IClusterMutexProvider
    {
        public ConcurrentQueue<IClusterMutex> Acquired { get; } = new();

        public async Task<IClusterMutex?> TryAcquireAsync(string key, CancellationToken cancellationToken = default)
        {
            var mutex = await inner.TryAcquireAsync(key, cancellationToken);
            if (mutex is not null)
            {
                Acquired.Enqueue(mutex);
            }

            return mutex;
        }
    }

    private sealed class LineLogger : ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Text)> lines = new();

        public int Count(LogLevel level, string containing) => lines.Count(seen => seen.Level == level && seen.Text.Contains(containing, StringComparison.Ordinal));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue((logLevel, formatter(state, exception)));
    }
}
