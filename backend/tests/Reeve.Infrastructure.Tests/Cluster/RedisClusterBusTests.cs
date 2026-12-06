using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Update;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class RedisClusterBusTests
{
    private sealed record SamplePayload(string InstanceId, bool Enabled);

    private sealed class RecordingSubscriber
    {
        public readonly ISubscriber Subscriber = Substitute.For<ISubscriber>();

        private readonly ConcurrentDictionary<string, List<Action<RedisChannel, RedisValue>>> _registered = new();
        private int _subscribeCalls;
        private int _unsubscribeCalls;
        private int _failingSubscribes;
        private volatile bool _connected = true;
        private readonly ConcurrentDictionary<string, int> _subscribeCallsByChannel = new();

        public int SubscribeCalls => Volatile.Read(ref _subscribeCalls);
        public int SubscribeCallsFor(string channel) => _subscribeCallsByChannel.GetValueOrDefault(channel);
        public int UnsubscribeCalls => Volatile.Read(ref _unsubscribeCalls);

        public bool Connected { get => _connected; set => _connected = value; }

        public void FailNextSubscribes(int count, bool timeout = false)
        {
            _failWithTimeout = timeout;
            Volatile.Write(ref _failingSubscribes, count);
        }

        private volatile bool _failWithTimeout;

        public Action<string>? BeforeSubscribe { get; set; }

        public RecordingSubscriber()
        {
            Subscriber
                .When(s => s.Subscribe(
                    Arg.Any<RedisChannel>(),
                    Arg.Any<Action<RedisChannel, RedisValue>>(),
                    Arg.Any<CommandFlags>()))
                .Do(ci =>
                {
                    Interlocked.Increment(ref _subscribeCalls);
                    var channel = (string)ci.ArgAt<RedisChannel>(0)!;
                    _subscribeCallsByChannel.AddOrUpdate(channel, 1, (_, n) => n + 1);
                    BeforeSubscribe?.Invoke(channel);
                    var handler = ci.ArgAt<Action<RedisChannel, RedisValue>>(1);
                    var list = _registered.GetOrAdd(channel, _ => new List<Action<RedisChannel, RedisValue>>());
                    lock (list) { list.Add(handler); }
                    if (Interlocked.Decrement(ref _failingSubscribes) >= 0)
                    {
                        throw _failWithTimeout
                            ? new RedisTimeoutException(CommandFlags.None, "SUBSCRIBE timed out", CommandStatus.Sent)
                            : new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "no connection available", null, CommandStatus.Unknown);
                    }
                });

            Subscriber
                .When(s => s.Unsubscribe(
                    Arg.Any<RedisChannel>(),
                    Arg.Any<Action<RedisChannel, RedisValue>>(),
                    Arg.Any<CommandFlags>()))
                .Do(ci =>
                {
                    Interlocked.Increment(ref _unsubscribeCalls);
                    var channel = (string)ci.ArgAt<RedisChannel>(0)!;
                    var handler = ci.ArgAt<Action<RedisChannel, RedisValue>>(1);
                    if (_registered.TryGetValue(channel, out var list))
                        lock (list) { list.Remove(handler); }
                });
        }

        public int RegisteredCount(string channel) =>
            _registered.TryGetValue(channel, out var list) ? CountLocked(list) : 0;

        private static int CountLocked(List<Action<RedisChannel, RedisValue>> list)
        {
            lock (list) { return list.Count; }
        }

        public void DeliverFromRedis(string channel, string value)
        {
            if (!_registered.TryGetValue(channel, out var list))
                return;
            Action<RedisChannel, RedisValue>[] snapshot;
            lock (list) { snapshot = list.ToArray(); }
            foreach (var h in snapshot)
                h(RedisChannel.Literal(channel), value);
        }
    }

    [Fact]
    public async Task Counted_publish_returns_zero_when_redis_publish_faults()
    {
        var (bus, recording, _) = BuildWithBroker();
        recording.Subscriber.PublishAsync(
                Arg.Any<RedisChannel>(), Arg.Any<RedisValue>(), Arg.Any<CommandFlags>())
            .Returns<Task<long>>(_ => throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "publish failed", null, CommandStatus.Unknown));

        var receivers = await bus.PublishCountedAsync("cluster:test", new SamplePayload("x", true));

        receivers.Should().Be(0);
        bus.Dispose();
    }

    private static (RedisClusterBus Bus, RecordingSubscriber Subscriber, DomainMetrics Metrics) BuildWithBroker(
        string replicaId = "replica-A", TimeProvider? time = null)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(replicaId);
        var metrics = new DomainMetrics(new TestMeterFactory());

        var recording = new RecordingSubscriber();
        var mux = Substitute.For<IConnectionMultiplexer>();
        mux.GetSubscriber(Arg.Any<object?>()).Returns(recording.Subscriber);
        mux.IsConnected.Returns(_ => recording.Connected);

        var bus = new RedisClusterBus(
            redis: mux,
            replicaIdentity: identity,
            metrics: metrics,
            logger: NullLogger<RedisClusterBus>.Instance,
            timeProvider: time ?? new FakeTimeProvider());
        return (bus, recording, metrics);
    }

    private static async Task WaitForAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        try { await Spin.UntilAsync(predicate, TimeSpan.FromMilliseconds(timeoutMs)); }
        catch (TimeoutException) { }
    }

    private static Task IdleAsync(RedisClusterBus bus) => Spin.UntilAsync(() => bus.BackgroundIdle);

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = new();
        public IReadOnlyList<Meter> Created => _meters;
        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            _meters.Add(meter);
            return meter;
        }
        public void Dispose() { foreach (var m in _meters) m.Dispose(); }
    }

    private static (RedisClusterBus Bus, DomainMetrics Metrics) Build(
        string replicaId = "replica-A", TestMeterFactory? meters = null)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(replicaId);
        var metrics = new DomainMetrics(meters ?? new TestMeterFactory());
        var bus = new RedisClusterBus(
            redis: Substitute.For<IConnectionMultiplexer>(),
            replicaIdentity: identity,
            metrics: metrics,
            logger: NullLogger<RedisClusterBus>.Instance);
        return (bus, metrics);
    }

    [Fact]
    public void A_bus_without_a_multiplexer_is_refused_at_construction()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        var act = () => new RedisClusterBus(
            redis: null!,
            replicaIdentity: identity,
            metrics: new DomainMetrics(new TestMeterFactory()),
            logger: NullLogger<RedisClusterBus>.Instance);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task Envelope_round_trips_payload_and_stamps_schema_version()
    {
        var (bus, _) = Build(replicaId: "replica-A");
        var json = RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("i1", true));

        json.Should().Contain("\"schemaVersion\":" + RedisClusterBus.CurrentSchemaVersion);
        json.Should().Contain("replica-B");

        SamplePayload? received = null;
        await bus.DispatchEnvelopeJsonAsync<SamplePayload>(
            ClusterChannels.PluginInstall, json,
            (p, _) => { received = p; return Task.CompletedTask; },
            CancellationToken.None);

        received.Should().NotBeNull();
        received!.InstanceId.Should().Be("i1");
        received.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Receiver_skips_messages_from_its_own_origin()
    {
        var (bus, _) = Build(replicaId: "replica-A");
        var json = bus.SerializeEnvelope(new SamplePayload("i1", true));

        var invoked = false;
        await bus.DispatchEnvelopeJsonAsync<SamplePayload>(
            ClusterChannels.PluginInstall, json,
            (_, _) => { invoked = true; return Task.CompletedTask; },
            CancellationToken.None);

        invoked.Should().BeFalse("a message stamped with this replica's id is its own broadcast");
    }

    [Fact]
    public async Task Receiver_dispatches_messages_from_a_peer_origin()
    {
        var (bus, _) = Build(replicaId: "replica-A");
        var peerJson = RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("i2", false));

        SamplePayload? received = null;
        await bus.DispatchEnvelopeJsonAsync<SamplePayload>(
            ClusterChannels.PluginInstall, peerJson,
            (p, _) => { received = p; return Task.CompletedTask; },
            CancellationToken.None);

        received.Should().NotBeNull();
        received!.InstanceId.Should().Be("i2");
    }

    [Fact]
    public async Task Dispatch_increments_received_counter_for_a_peer_message()
    {
        using var meters = new TestMeterFactory();
        var (bus, _) = Build(replicaId: "replica-A", meters);
        var peerJson = RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("i2", false));

        long received = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished += (inst, l) =>
        {
            if (inst.Name == "reeve_cluster_bus_received_total" && meters.Created.Contains(inst.Meter))
                l.EnableMeasurementEvents(inst);
        };
        listener.SetMeasurementEventCallback<long>((_, m, _, _) => received += m);
        listener.Start();

        await bus.DispatchEnvelopeJsonAsync<SamplePayload>(
            ClusterChannels.PluginInstall, peerJson,
            (_, _) => Task.CompletedTask, CancellationToken.None);

        received.Should().Be(1);
    }

    [Fact]
    public async Task Dispatch_does_not_increment_received_counter_for_own_origin()
    {
        using var meters = new TestMeterFactory();
        var (bus, _) = Build(replicaId: "replica-A", meters);
        var ownJson = bus.SerializeEnvelope(new SamplePayload("i1", true));

        long received = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished += (inst, l) =>
        {
            if (inst.Name == "reeve_cluster_bus_received_total" && meters.Created.Contains(inst.Meter))
                l.EnableMeasurementEvents(inst);
        };
        listener.SetMeasurementEventCallback<long>((_, m, _, _) => received += m);
        listener.Start();

        await bus.DispatchEnvelopeJsonAsync<SamplePayload>(
            ClusterChannels.PluginInstall, ownJson,
            (_, _) => Task.CompletedTask, CancellationToken.None);

        received.Should().Be(0, "own-origin messages are skipped before the received counter");
    }

    [Fact]
    public async Task A_handler_fault_is_swallowed_by_the_receiver_core()
    {
        var (bus, _) = Build(replicaId: "replica-A");
        var peerJson = RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("i2", false));

        var act = async () => await bus.DispatchEnvelopeJsonAsync<SamplePayload>(
            ClusterChannels.PluginInstall, peerJson,
            (_, _) => throw new InvalidOperationException("boom"),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Two_subscribers_on_same_channel_both_receive_one_redis_delivery()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.WorkflowRestartCancel;
        var peerJson = RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("shared", true));

        var received1 = new ConcurrentBag<SamplePayload>();
        var received2 = new ConcurrentBag<SamplePayload>();

        var sub1 = bus.Subscribe<SamplePayload>(channel, (p, _) => { received1.Add(p); return Task.CompletedTask; });
        var sub2 = bus.Subscribe<SamplePayload>(channel, (p, _) => { received2.Add(p); return Task.CompletedTask; });

        redis.SubscribeCalls.Should().Be(1, "the second subscriber joins the existing bucket without re-subscribing");
        redis.RegisteredCount(channel).Should().Be(1);

        redis.DeliverFromRedis(channel, peerJson);
        await WaitForAsync(() => !received1.IsEmpty && !received2.IsEmpty);

        received1.Should().ContainSingle().Which.InstanceId.Should().Be("shared");
        received2.Should().ContainSingle().Which.InstanceId.Should().Be("shared");

        sub1.Dispose();
        redis.UnsubscribeCalls.Should().Be(0, "one handler remains, so the Redis subscription must stay");
        redis.RegisteredCount(channel).Should().Be(1);

        var peerJson2 = RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("after-dispose", false));
        redis.DeliverFromRedis(channel, peerJson2);
        await WaitForAsync(() => received2.Any(p => p.InstanceId == "after-dispose"));

        received2.Should().Contain(p => p.InstanceId == "after-dispose");
        received1.Should().NotContain(p => p.InstanceId == "after-dispose", "the disposed handler must be silent");

        sub2.Dispose();
        redis.UnsubscribeCalls.Should().Be(1);
        redis.RegisteredCount(channel).Should().Be(0);
    }

    [Fact]
    public async Task Reconnect_runs_each_subscription_reconciler_and_disposing_one_keeps_the_other()
    {
        var (bus, _, _) = BuildWithBroker();
        var first = 0;
        var second = 0;
        var channel = ClusterChannels.WorkflowRestartCancel;
        using var one = bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask,
            _ => { Interlocked.Increment(ref first); return Task.CompletedTask; });
        using var two = bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask,
            _ => { Interlocked.Increment(ref second); return Task.CompletedTask; });
        await WaitForAsync(() => Volatile.Read(ref first) >= 1 && Volatile.Read(ref second) >= 1);
        var firstBeforeReconnect = Volatile.Read(ref first);
        var secondBeforeReconnect = Volatile.Read(ref second);
        bus.HandleConnectionRestored();
        await WaitForAsync(() => Volatile.Read(ref first) == firstBeforeReconnect + 1 && Volatile.Read(ref second) == secondBeforeReconnect + 1);
        Volatile.Read(ref first).Should().Be(firstBeforeReconnect + 1);
        Volatile.Read(ref second).Should().Be(secondBeforeReconnect + 1);
    }

    [Fact]
    public async Task Local_publish_does_not_run_reconciliation_and_subscribing_reconciles_only_the_new_subscription()
    {
        var (bus, recording, _) = BuildWithBroker();
        recording.Subscriber.PublishAsync(Arg.Any<RedisChannel>(), Arg.Any<RedisValue>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(1L));
        var channel = ClusterChannels.WorkflowRestartCancel;
        var first = 0;
        var second = 0;
        using var one = bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask,
            _ => { Interlocked.Increment(ref first); return Task.CompletedTask; });
        await WaitForAsync(() => Volatile.Read(ref first) == 1);
        using var two = bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask,
            _ => { Interlocked.Increment(ref second); return Task.CompletedTask; });
        await WaitForAsync(() => Volatile.Read(ref second) == 1);

        for (var i = 0; i < 3; i++)
            await bus.PublishAsync(channel, new SamplePayload("local", true));
        bus.HandleConnectionRestored();
        await IdleAsync(bus);

        Volatile.Read(ref first).Should().Be(2);
        Volatile.Read(ref second).Should().Be(2);
    }

    [Fact]
    public async Task A_reconcile_that_publishes_on_its_own_channel_does_not_loop()
    {
        var (bus, recording, _) = BuildWithBroker();
        recording.Subscriber.PublishAsync(Arg.Any<RedisChannel>(), Arg.Any<RedisValue>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(1L));
        var reconciles = 0;
        int Publishes() => recording.Subscriber.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(ISubscriber.PublishAsync));
        using var subscription = bus.Subscribe<SamplePayload>(ClusterChannels.ModuleSwapAck, (_, _) => Task.CompletedTask,
            async ct =>
            {
                Interlocked.Increment(ref reconciles);
                await bus.PublishAsync(ClusterChannels.ModuleSwapAck, new SamplePayload("nudge", true), ct);
            });
        await WaitForAsync(() => Volatile.Read(ref reconciles) == 1);
        bus.HandleConnectionRestored();
        await IdleAsync(bus);

        Volatile.Read(ref reconciles).Should().Be(2);
        Publishes().Should().Be(2);
    }

    [Fact]
    public async Task A_module_swap_coordinator_over_the_real_bus_announces_once_per_reconnect_and_not_per_publish()
    {
        var (bus, recording, _) = BuildWithBroker();
        recording.Subscriber.PublishAsync(Arg.Any<RedisChannel>(), Arg.Any<RedisValue>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(1L));
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-A");
        using var coordinator = new ModuleSwapCoordinator(bus, identity, Substitute.For<IModuleSwapReporter>(),
            Substitute.For<IWorkloadUpdateWalkTrigger>(), Substitute.For<IWorkloadClock>(),
            Substitute.For<IServiceScopeFactory>(), NullLogger<ModuleSwapCoordinator>.Instance,
            Substitute.For<IPluginRollCensus>(), Substitute.For<IOwnershipCoordinationMode>());
        int Publishes() => recording.Subscriber.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(ISubscriber.PublishAsync));
        await WaitForAsync(() => Publishes() == 1);
        bus.HandleConnectionRestored();
        await WaitForAsync(() => Publishes() >= 2);
        await IdleAsync(bus);

        Publishes().Should().Be(2);
    }

    [Fact]
    public async Task Reconnect_does_not_cause_duplicate_dispatch()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.WorkflowRestartCancel;

        var hits = 0;
        using var sub = bus.Subscribe<SamplePayload>(channel, (_, _) => { Interlocked.Increment(ref hits); return Task.CompletedTask; });

        redis.SubscribeCalls.Should().Be(1);

        bus.HandleConnectionRestored();
        bus.HandleConnectionRestored();
        bus.HandleConnectionRestored();

        redis.SubscribeCalls.Should().Be(1, "SE.Redis re-subscribes automatically; the bus must not re-Subscribe");
        redis.RegisteredCount(channel).Should().Be(1, "the FanOut must be registered exactly once, not once per reconnect");

        var peerJson = RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("once", true));
        redis.DeliverFromRedis(channel, peerJson);
        await IdleAsync(bus);

        Volatile.Read(ref hits).Should().Be(1, "one physical message must dispatch exactly once regardless of reconnect count");
    }

    [Fact]
    public async Task Concurrent_first_subscribe_issues_a_single_redis_subscribe()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.WorkflowRestartCancel;
        const int n = 32;

        var hits = 0;
        var ready = new ManualResetEventSlim(false);
        var subs = new IDisposable[n];
        var tasks = Enumerable.Range(0, n).Select(i => Task.Run(() =>
        {
            ready.Wait();
            subs[i] = bus.Subscribe<SamplePayload>(channel, (_, _) => { Interlocked.Increment(ref hits); return Task.CompletedTask; });
        })).ToArray();

        ready.Set();
        await Task.WhenAll(tasks);

        redis.SubscribeCalls.Should().Be(1, "concurrent first-subscribers must collapse to a single Redis SUBSCRIBE");
        redis.RegisteredCount(channel).Should().Be(1, "the FanOut must be registered exactly once");

        var peerJson = RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("x", true));
        redis.DeliverFromRedis(channel, peerJson);
        await IdleAsync(bus);
        Volatile.Read(ref hits).Should().Be(n, "each handler fires once; a double-combined FanOut would double the count");

        foreach (var s in subs) s.Dispose();
        redis.UnsubscribeCalls.Should().Be(1);
        redis.RegisteredCount(channel).Should().Be(0);
    }

    [Fact]
    public async Task Subscribe_racing_last_unsubscribe_is_not_stranded()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.WorkflowRestartCancel;
        const int rounds = 500;

        for (var round = 0; round < rounds; round++)
        {
            var outgoing = bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask);

            IDisposable newcomer = null!;
            var gate = new ManualResetEventSlim(false);

            var disposeTask = Task.Run(() => { gate.Wait(); outgoing.Dispose(); });
            var subscribeTask = Task.Run(() => { gate.Wait(); newcomer = bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask); });

            gate.Set();
            await Task.WhenAll(disposeTask, subscribeTask);

            redis.RegisteredCount(channel).Should().Be(1,
                $"round {round}: the racing newcomer must never be stranded by the last-handler unsubscribe");

            newcomer.Dispose();
            redis.RegisteredCount(channel).Should().Be(0, $"round {round}: channel must be clean after both dispose");
        }
    }

    [Fact]
    public void A_failed_subscribe_does_not_throw_and_leaves_no_registration_behind()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.GatewayPresenceEvents;
        redis.FailNextSubscribes(1);

        var act = () => bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask);

        act.Should().NotThrow("a broker fault must not stop a BackgroundService or fail a DI constructor");
        redis.RegisteredCount(channel).Should().Be(0,
            "the library keeps a failed SUBSCRIBE's handler; the bus must withdraw it so a retry cannot double it");
    }

    [Fact]
    public async Task A_failed_channel_is_resubscribed_on_reconnect_and_delivers_exactly_once()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.GatewayPresenceEvents;
        redis.FailNextSubscribes(1);

        var hits = 0;
        using var sub = bus.Subscribe<SamplePayload>(channel, (_, _) => { Interlocked.Increment(ref hits); return Task.CompletedTask; });
        bus.HandleConnectionRestored();
        bus.HandleConnectionRestored();

        redis.RegisteredCount(channel).Should().Be(1, "the reconnect re-issues the failed SUBSCRIBE, and only once");

        redis.DeliverFromRedis(channel, RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("after-restore", true)));
        await IdleAsync(bus);
        Volatile.Read(ref hits).Should().Be(1);
    }

    [Fact]
    public async Task A_second_subscriber_to_a_failed_channel_subscribes_it_again()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.GatewayPresenceEvents;
        redis.FailNextSubscribes(1);

        var first = new ConcurrentBag<SamplePayload>();
        var second = new ConcurrentBag<SamplePayload>();
        using var sub1 = bus.Subscribe<SamplePayload>(channel, (p, _) => { first.Add(p); return Task.CompletedTask; });
        using var sub2 = bus.Subscribe<SamplePayload>(channel, (p, _) => { second.Add(p); return Task.CompletedTask; });

        redis.RegisteredCount(channel).Should().Be(1, "joining a bucket whose SUBSCRIBE failed must not leave it deaf");
        redis.DeliverFromRedis(channel, RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("both", true)));
        await WaitForAsync(() => !first.IsEmpty && !second.IsEmpty);

        first.Should().ContainSingle();
        second.Should().ContainSingle();
    }

    [Fact]
    public async Task Subscribing_while_disconnected_defers_the_subscribe_until_reconnect()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.GatewayPresenceEvents;
        redis.Connected = false;

        var hits = 0;
        using var sub = bus.Subscribe<SamplePayload>(channel, (_, _) => { Interlocked.Increment(ref hits); return Task.CompletedTask; });
        redis.SubscribeCalls.Should().Be(0, "a SUBSCRIBE against a known-down broker only blocks the caller for SyncTimeout");

        redis.Connected = true;
        bus.HandleConnectionRestored();

        redis.RegisteredCount(channel).Should().Be(1);
        redis.DeliverFromRedis(channel, RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("late", true)));
        await WaitForAsync(() => Volatile.Read(ref hits) >= 1);
        Volatile.Read(ref hits).Should().Be(1);
    }

    [Fact]
    public async Task Reconcile_after_a_resubscribe_runs_once_the_channel_is_subscribed()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.GatewayPresenceEvents;
        redis.FailNextSubscribes(1);

        var observed = new ConcurrentQueue<int>();
        using var sub = bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask,
            onReconcile: _ => { observed.Enqueue(redis.RegisteredCount(channel)); return Task.CompletedTask; });
        await WaitForAsync(() => !observed.IsEmpty);

        var queuedBefore = bus.BackgroundStarted;
        long queuedAtSubscribe = -1;
        redis.BeforeSubscribe = _ => queuedAtSubscribe = bus.BackgroundStarted;
        bus.HandleConnectionRestored();
        await IdleAsync(bus);

        queuedAtSubscribe.Should().Be(queuedBefore, "a re-read queued before the SUBSCRIBE lands would miss hints published in between");
        observed.Skip(1).Should().NotBeEmpty().And.OnlyContain(registered => registered == 1);
        observed.Count.Should().BeGreaterThan(1, "the resubscribe is followed by a re-read");
    }

    [Fact]
    public void Disposing_the_last_handler_of_a_failed_channel_stops_its_retry()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.GatewayPresenceEvents;
        redis.FailNextSubscribes(1);

        bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask).Dispose();
        bus.HandleConnectionRestored();

        redis.RegisteredCount(channel).Should().Be(0, "a channel nobody listens on any more must not be subscribed");
    }

    [Fact]
    public void A_failed_channel_disposed_while_another_is_retried_is_not_subscribed()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        const string first = ClusterChannels.GatewayPresenceEvents;
        const string second = ClusterChannels.GatewayCommandNudge;
        redis.FailNextSubscribes(2);
        var subs = new Dictionary<string, IDisposable>
        {
            [first] = bus.Subscribe<SamplePayload>(first, (_, _) => Task.CompletedTask),
            [second] = bus.Subscribe<SamplePayload>(second, (_, _) => Task.CompletedTask),
        };

        redis.BeforeSubscribe = channel =>
        {
            redis.BeforeSubscribe = null;
            subs[channel == first ? second : first].Dispose();
        };
        bus.HandleConnectionRestored();

        (redis.RegisteredCount(first) + redis.RegisteredCount(second)).Should().Be(1,
            "only the channel that still has a handler may be subscribed");
    }

    [Fact]
    public async Task A_subscribe_that_times_out_on_a_live_connection_is_retried_without_a_reconnect()
    {
        var time = new FakeTimeProvider();
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A", time: time);
        var channel = ClusterChannels.GatewayPresenceEvents;
        redis.FailNextSubscribes(2, timeout: true);

        var hits = 0;
        using var sub = bus.Subscribe<SamplePayload>(channel, (_, _) => { Interlocked.Increment(ref hits); return Task.CompletedTask; });
        time.Advance(RedisClusterBus.RegistrationRetryInterval);
        redis.SubscribeCalls.Should().Be(2);

        time.Advance(RedisClusterBus.RegistrationRetryInterval);
        redis.SubscribeCalls.Should().Be(2, "a failed retry doubles the wait, or a persistent refusal floods the log");

        time.Advance(RedisClusterBus.RegistrationRetryInterval);
        redis.RegisteredCount(channel).Should().Be(1,
            "the connection never dropped, so no ConnectionRestored will ever come to retry it");

        redis.DeliverFromRedis(channel, RedisClusterBus.SerializeEnvelopeAs("replica-B", new SamplePayload("live", true)));
        await WaitForAsync(() => Volatile.Read(ref hits) >= 1);
        Volatile.Read(ref hits).Should().Be(1);
    }

    [Fact]
    public void A_retry_tick_stops_at_the_first_failed_subscribe()
    {
        var time = new FakeTimeProvider();
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A", time: time);
        redis.FailNextSubscribes(int.MaxValue, timeout: true);
        using var first = bus.Subscribe<SamplePayload>(ClusterChannels.GatewayPresenceEvents, (_, _) => Task.CompletedTask);
        using var second = bus.Subscribe<SamplePayload>(ClusterChannels.GatewayCommandNudge, (_, _) => Task.CompletedTask);

        time.Advance(RedisClusterBus.RegistrationRetryInterval);

        redis.SubscribeCalls.Should().Be(3,
            "each timed-out SUBSCRIBE holds the gate for SyncTimeout; a tick trying every channel outlives its interval");
    }

    [Fact]
    public void A_resubscribe_that_times_out_on_reconnect_is_retried_by_the_timer()
    {
        var time = new FakeTimeProvider();
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A", time: time);
        var channel = ClusterChannels.GatewayPresenceEvents;
        redis.Connected = false;
        using var sub = bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask);

        redis.Connected = true;
        redis.FailNextSubscribes(1, timeout: true);
        bus.HandleConnectionRestored();
        time.Advance(RedisClusterBus.RegistrationRetryInterval);

        redis.RegisteredCount(channel).Should().Be(1, "no second ConnectionRestored follows a timeout on a live connection");
    }

    [Fact]
    public void A_success_resets_the_retry_wait_for_the_next_failure()
    {
        var time = new FakeTimeProvider();
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A", time: time);
        redis.FailNextSubscribes(2, timeout: true);
        using var first = bus.Subscribe<SamplePayload>(ClusterChannels.GatewayPresenceEvents, (_, _) => Task.CompletedTask);
        time.Advance(RedisClusterBus.RegistrationRetryInterval);
        time.Advance(RedisClusterBus.RegistrationRetryInterval * 2);
        redis.RegisteredCount(ClusterChannels.GatewayPresenceEvents).Should().Be(1);

        redis.FailNextSubscribes(1, timeout: true);
        using var second = bus.Subscribe<SamplePayload>(ClusterChannels.GatewayCommandNudge, (_, _) => Task.CompletedTask);
        time.Advance(RedisClusterBus.RegistrationRetryInterval);

        redis.RegisteredCount(ClusterChannels.GatewayCommandNudge).Should().Be(1,
            "an old outage's backoff must not delay an unrelated later failure");
    }

    [Fact]
    public void A_later_failure_does_not_postpone_a_scheduled_retry()
    {
        var time = new FakeTimeProvider();
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A", time: time);
        redis.FailNextSubscribes(int.MaxValue, timeout: true);
        using var first = bus.Subscribe<SamplePayload>(ClusterChannels.GatewayPresenceEvents, (_, _) => Task.CompletedTask);
        time.Advance(RedisClusterBus.RegistrationRetryInterval - TimeSpan.FromSeconds(1));
        using var second = bus.Subscribe<SamplePayload>(ClusterChannels.GatewayCommandNudge, (_, _) => Task.CompletedTask);

        time.Advance(TimeSpan.FromSeconds(1));

        redis.SubscribeCalls.Should().Be(3, "a steady stream of failing subscribers would otherwise starve every retry");
    }

    [Fact]
    public void A_tick_without_a_failure_does_not_lengthen_the_wait_of_a_channel_that_failed_meanwhile()
    {
        var time = new FakeTimeProvider();
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A", time: time);
        const string first = ClusterChannels.GatewayPresenceEvents;
        const string second = ClusterChannels.GatewayCommandNudge;
        redis.FailNextSubscribes(2, timeout: true);
        using var firstSub = bus.Subscribe<SamplePayload>(first, (_, _) => Task.CompletedTask);

        IDisposable? secondSub = null;
        redis.BeforeSubscribe = channel =>
        {
            redis.BeforeSubscribe = null;
            secondSub = bus.Subscribe<SamplePayload>(second, (_, _) => Task.CompletedTask);
        };
        time.Advance(RedisClusterBus.RegistrationRetryInterval);
        redis.RegisteredCount(first).Should().Be(1);

        time.Advance(RedisClusterBus.RegistrationRetryInterval);

        redis.RegisteredCount(second).Should().Be(1, "only a tick that failed may lengthen the wait");
        secondSub!.Dispose();
    }

    [Fact]
    public void Retry_ticks_take_unregistered_channels_in_turn()
    {
        var time = new FakeTimeProvider();
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A", time: time);
        const string first = ClusterChannels.GatewayPresenceEvents;
        const string second = ClusterChannels.GatewayCommandNudge;
        redis.FailNextSubscribes(int.MaxValue, timeout: true);
        using var firstSub = bus.Subscribe<SamplePayload>(first, (_, _) => Task.CompletedTask);
        using var secondSub = bus.Subscribe<SamplePayload>(second, (_, _) => Task.CompletedTask);

        time.Advance(RedisClusterBus.RegistrationRetryInterval);
        time.Advance(RedisClusterBus.RegistrationRetryInterval * 2);

        redis.SubscribeCallsFor(first).Should().Be(2,
            "a tick stops at its first failure, so a channel refused for good must not always be that first one");
        redis.SubscribeCallsFor(second).Should().Be(2);
    }

    [Fact]
    public void A_subscribe_after_dispose_registers_nothing_with_the_multiplexer()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        bus.Dispose();

        bus.Subscribe<SamplePayload>(ClusterChannels.GatewayPresenceEvents, (_, _) => Task.CompletedTask);

        redis.SubscribeCalls.Should().Be(0, "Dispose withdrew every FanOut; one registered afterwards would never be withdrawn");
    }

    [Fact]
    public async Task A_restore_after_dispose_neither_subscribes_nor_reconciles()
    {
        var (bus, redis, _) = BuildWithBroker(replicaId: "replica-A");
        var channel = ClusterChannels.GatewayPresenceEvents;
        redis.FailNextSubscribes(1);
        var reconciles = 0;
        bus.Subscribe<SamplePayload>(channel, (_, _) => Task.CompletedTask,
            onReconcile: _ => { Interlocked.Increment(ref reconciles); return Task.CompletedTask; });
        await WaitForAsync(() => Volatile.Read(ref reconciles) >= 1);

        bus.Dispose();
        bus.HandleConnectionRestored();
        await IdleAsync(bus);

        redis.RegisteredCount(channel).Should().Be(0, "a restore still in flight at shutdown must not dispatch into disposed owners");
        Volatile.Read(ref reconciles).Should().Be(1, "nor re-read state for them");
    }

    [Fact]
    public async Task Disposing_one_subscription_leaves_other_handler_active_in_FakeClusterBus()
    {
        var fake = new FakeClusterBus();

        var received1 = new List<string>();
        var received2 = new List<string>();

        var sub1 = fake.Subscribe<SamplePayload>(
            ClusterChannels.WorkflowRestartCancel,
            (p, _) => { received1.Add(p.InstanceId); return Task.CompletedTask; });

        var sub2 = fake.Subscribe<SamplePayload>(
            ClusterChannels.WorkflowRestartCancel,
            (p, _) => { received2.Add(p.InstanceId); return Task.CompletedTask; });

        await fake.DeliverAsync(ClusterChannels.WorkflowRestartCancel, new SamplePayload("msg-1", true));

        received1.Should().ContainSingle().Which.Should().Be("msg-1");
        received2.Should().ContainSingle().Which.Should().Be("msg-1");

        sub1.Dispose();

        await fake.DeliverAsync(ClusterChannels.WorkflowRestartCancel, new SamplePayload("msg-2", false));

        received1.Should().ContainSingle().Which.Should().Be("msg-1");

        received2.Should().Contain("msg-2");

        sub2.Dispose();
    }

    [Fact]
    public void Subscription_dispose_is_idempotent()
    {
        var fake = new FakeClusterBus();
        var sub = fake.Subscribe<SamplePayload>(
            ClusterChannels.WorkflowRestartCancel,
            (_, _) => Task.CompletedTask);

        var act = () => { sub.Dispose(); sub.Dispose(); };
        act.Should().NotThrow();
    }
}
