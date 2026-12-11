using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Feeds;

internal sealed class FeedEndpointRig : IAsyncDisposable
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    public const string PingTarget = "test.ping";

    public static readonly Guid DeviceId = Guid.Parse("2d4f6a81-3b5c-4e7d-9f01-a2b3c4d5e6f7");

    private static readonly PoolSessionOptions SteadySession = new()
    {
        HeartbeatInterval = TimeSpan.FromHours(1),
        LivenessTimeout = TimeSpan.FromHours(2),
    };

    private readonly CancellationTokenSource lost = new();
    private readonly PoolReplica replica;
    private readonly SwitchableReplicas replicas;
    private readonly LoggerFactory loggerFactory;

    private FeedEndpointRig()
    {
        Clock = new FakeTimeProvider();
        Pair = new SessionPair(SteadySession, Clock);
        loggerFactory = new LoggerFactory([Logs]);
        Handles = new PooledHandles(Clock, NullLogger<PooledHandles>.Instance);
        Bindings = new PooledBindings([Handles], NullLogger<PooledBindings>.Instance);
        Calls = new RecordingPoolCaller(new GatedPoolCaller(Pair.A, Clock));
        replica = new PoolReplica(PoolIds.Default, ReplicaId, Environment.ProcessId, Calls, lost.Token);
        replicas = new SwitchableReplicas(replica);
        var endpoints = new FeedHostEndpoints(
            new HostEndpoints(Bindings, NullLogger<HostEndpoints>.Instance),
            Handles,
            new PoolCalls(() => replicas, TestPoolLaunches.Child()),
            Clock,
            loggerFactory.CreateLogger<FeedHostEndpoints>());
        endpoints.Register(Pair.A, ReplicaId);
        var json = PoolFeedJson.Default;
        Pair.B.Handle(FeedTargets.State, json.StateDeliveryRequest, json.FeedDeliveryResponse, async (request, _, cancellationToken) =>
        {
            StateArrivals.Add(request);
            return await OnState(request, cancellationToken).ConfigureAwait(false);
        });
        Pair.B.Handle(PingTarget, PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, (_, _, _) => Task.FromResult(new PoolEmpty()));
        Pair.B.Handle(FeedTargets.Typed, json.TypedDeliveryRequest, json.FeedDeliveryResponse, async (request, _, cancellationToken) =>
        {
            TypedArrivals.Add(request);
            return await OnTyped(request, cancellationToken).ConfigureAwait(false);
        });
    }

    public FakeTimeProvider Clock { get; }

    public RecordingLoggerProvider Logs { get; } = new();

    public PoolReplicaId ReplicaId { get; } = PoolReplicaId.New();

    public SessionPair Pair { get; }

    public PooledHandles Handles { get; }

    public PooledBindings Bindings { get; }

    public RecordingPoolCaller Calls { get; }

    public Arrivals<StateDeliveryRequest> StateArrivals { get; } = new();

    public Arrivals<TypedDeliveryRequest> TypedArrivals { get; } = new();

    public Func<StateDeliveryRequest, CancellationToken, Task<FeedDeliveryResponse>> OnState { get; set; } =
        (_, _) => Task.FromResult(new FeedDeliveryResponse(true));

    public Func<TypedDeliveryRequest, CancellationToken, Task<FeedDeliveryResponse>> OnTyped { get; set; } =
        (_, _) => Task.FromResult(new FeedDeliveryResponse(true));

    public static async Task<FeedEndpointRig> StartAsync()
    {
        var rig = new FeedEndpointRig();
        await rig.Pair.StartAsync();
        return rig;
    }

    public Task LookedUpWhileStopped => replicas.LookedUpWhileStopped;

    public Arrivals<bool> Lookups => replicas.Lookups;

    public void PoolStops() => replicas.Current = null;

    public void PoolIsLost() => lost.Cancel();


    public void PoolReturns() => replicas.Current = replica;

    public BoundFeeds Bind(bool grantsDevicesRead = true)
    {
        var instanceId = Guid.NewGuid();
        var ownership = new PluginDeviceOwnershipIndex();
        var stateSource = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var typedSource = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var stateObserved = new ObservedStateFeed(stateSource);
        var typedObserved = new ObservedTypedFeed(typedSource);
        var stateFeed = new PluginScopedDeviceStateFeed(instanceId, PluginDeviceTypeScope.AllTypes, ownership, stateObserved, loggerFactory.CreateLogger("state-queue"), Clock);
        var typedFeed = new PluginScopedTypedDeviceStateFeed(instanceId, PluginDeviceTypeScope.AllTypes, ownership, typedObserved, loggerFactory.CreateLogger("typed-queue"), Clock);
        var access = Substitute.For<IDeviceReadAccess>();
        access.StateFeed.Returns(stateFeed);
        access.TypedStateFeed.Returns(typedFeed);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IDeviceReadAccess>().Returns(grantsDevicesRead ? access : null);
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", instanceId, ReplicaId, host);
        Bindings.Bind(binding);
        return new BoundFeeds(binding, ownership, stateSource, typedSource, stateObserved, typedObserved, stateFeed, typedFeed);
    }

    public async Task<Guid> SubscribeAsync(BoundFeeds bound, FeedKind kind = FeedKind.State)
    {
        var subscriptionId = Guid.NewGuid();
        await SubscribeWithAsync(bound, subscriptionId, kind);
        return subscriptionId;
    }

    public Task<PoolEmpty> SubscribeWithAsync(BoundFeeds bound, Guid subscriptionId, FeedKind kind) =>
        Pair.B.CallAsync(
            FeedTargets.Subscribe,
            new FeedSubscribeRequest(bound.Binding.SubjectId, subscriptionId, kind),
            PoolFeedJson.Default.FeedSubscribeRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            BindingMeta.Of(bound.Binding),
            CancellationToken.None);

    public Task<JsonElement> SubscribeRawAsync(BoundFeeds bound, string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        return Pair.B.CallAsync(FeedTargets.Subscribe, document.RootElement.Clone(), null, BindingMeta.Of(bound.Binding), CancellationToken.None);
    }

    public Task<PoolEmpty> UnsubscribeAsync(BoundFeeds bound, Guid subscriptionId) =>
        Pair.B.CallAsync(
            FeedTargets.Unsubscribe,
            new FeedUnsubscribeRequest(bound.Binding.SubjectId, subscriptionId),
            PoolFeedJson.Default.FeedUnsubscribeRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            BindingMeta.Of(bound.Binding),
            CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await Pair.DisposeAsync();
        await Handles.DisposeAsync();
        loggerFactory.Dispose();
        lost.Dispose();
    }

    internal sealed class BoundFeeds(
        PooledBinding binding,
        PluginDeviceOwnershipIndex ownership,
        InfrastructureDeviceStateFeed stateSource,
        InfrastructureTypedDeviceStateFeed typedSource,
        ObservedStateFeed state,
        ObservedTypedFeed typed,
        PluginScopedDeviceStateFeed stateFeed,
        PluginScopedTypedDeviceStateFeed typedFeed)
    {
        public void DisposeFeeds()
        {
            stateFeed.Dispose();
            typedFeed.Dispose();
        }

        public PooledBinding Binding { get; } = binding;

        public IReadOnlyCollection<object> ScopedFeeds => [stateFeed, typedFeed];

        public ObservedStateFeed State { get; } = state;

        public ObservedTypedFeed Typed { get; } = typed;

        public Task PublishStateAsync(string sourceId, string? stateJson, IReadOnlyDictionary<string, string?>? canonical = null, DateTimeOffset? sourceTimestamp = null)
        {
            Own(sourceId);
            var snapshot = new DeviceStateSnapshot(DeviceId, sourceId, stateJson, new DateTimeOffset(2026, 12, 2, 9, 15, 0, TimeSpan.Zero), sourceTimestamp)
            {
                CanonicalState = canonical,
            };
            return stateSource.PublishAsync(snapshot, CancellationToken.None);
        }

        public Task PublishTypedAsync(string sourceId, string deviceType, bool online, IReadOnlyDictionary<string, JsonElement> properties)
        {
            Own(sourceId);
            return typedSource.PublishAsync(
                new TypedDeviceSnapshot(DeviceId, sourceId, deviceType, online, properties, new DateTimeOffset(2026, 12, 2, 9, 15, 0, TimeSpan.Zero)),
                CancellationToken.None);
        }

        private void Own(string sourceId) =>
            ownership.Upsert(sourceId, new OwnedDevice(Binding.SubjectId, DeviceId, "lock"));
    }

    internal sealed class Arrivals<T>
    {
        private readonly object gate = new();
        private readonly List<T> items = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> waiters = [];

        public IReadOnlyList<T> Items
        {
            get
            {
                lock (gate)
                {
                    return [.. items];
                }
            }
        }

        public void Add(T item)
        {
            lock (gate)
            {
                items.Add(item);
                foreach (var waiter in waiters.Where(waiter => items.Count >= waiter.Count).ToList())
                {
                    waiters.Remove(waiter);
                    waiter.Signal.TrySetResult();
                }
            }
        }

        public async Task<IReadOnlyList<T>> WaitForAsync(int count)
        {
            TaskCompletionSource signal;
            lock (gate)
            {
                if (items.Count >= count)
                {
                    return [.. items];
                }

                signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((count, signal));
            }

            await signal.Task.WaitAsync(Guard);
            return Items;
        }
    }

    internal sealed class ObservedStateFeed(IDeviceStateFeed inner) : IDeviceStateFeed
    {
        private readonly object gate = new();
        private readonly TaskCompletionSource unsubscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int subscribed;
        private int held;
        private int unsubscriptions;

        public int Subscriptions
        {
            get
            {
                lock (gate)
                {
                    return subscribed;
                }
            }
        }

        public int Held
        {
            get
            {
                lock (gate)
                {
                    return held;
                }
            }
        }

        public int Unsubscriptions
        {
            get
            {
                lock (gate)
                {
                    return unsubscriptions;
                }
            }
        }

        public Task Unsubscribed => unsubscribed.Task;

        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
        {
            lock (gate)
            {
                subscribed++;
                held++;
            }

            inner.Subscribe(handler);
        }

        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
        {
            inner.Unsubscribe(handler);
            lock (gate)
            {
                held--;
                unsubscriptions++;
            }

            unsubscribed.TrySetResult();
        }
    }

    internal sealed class ObservedTypedFeed(ITypedDeviceStateFeed inner) : ITypedDeviceStateFeed
    {
        private readonly object gate = new();
        private readonly TaskCompletionSource unsubscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int subscribed;
        private int held;

        public int Subscriptions
        {
            get
            {
                lock (gate)
                {
                    return subscribed;
                }
            }
        }

        public int Held
        {
            get
            {
                lock (gate)
                {
                    return held;
                }
            }
        }

        public Task Unsubscribed => unsubscribed.Task;

        public void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler)
        {
            lock (gate)
            {
                subscribed++;
                held++;
            }

            inner.Subscribe(handler);
        }

        public void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler)
        {
            inner.Unsubscribe(handler);
            lock (gate)
            {
                held--;
            }

            unsubscribed.TrySetResult();
        }
    }

    private sealed class SwitchableReplicas(PoolReplica initial) : IPoolReplicas
    {
        private readonly TaskCompletionSource lookedUpWhileStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private PoolReplica? current = initial;

        public Task LookedUpWhileStopped => lookedUpWhileStopped.Task;

        public PoolReplica? Current
        {
            get => Volatile.Read(ref current);
            set => Volatile.Write(ref current, value);
        }

        public PoolReplica? TryGetLocal(string poolId) => Current;

        public Arrivals<bool> Lookups { get; } = new();

        public PoolReplica? Find(PoolReplicaId replicaId)
        {
            Lookups.Add(true);
            if (Current is { } running && running.ReplicaId == replicaId)
            {
                return running;
            }

            lookedUpWhileStopped.TrySetResult();
            return null;
        }

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) =>
            Task.FromResult(Current ?? throw new InvalidOperationException("The pool is not running."));

        public void Abandon(PoolReplicaId replicaId, string reason)
        {
        }
    }
}
