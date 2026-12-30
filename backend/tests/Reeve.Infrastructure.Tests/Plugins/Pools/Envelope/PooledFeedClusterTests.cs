using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Lifecycle;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class PooledFeedClusterTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly Guid DeviceA = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid DeviceB = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly int Capacity = Reeve.PluginHost.Protocol.Feeds.PluginFeedSubscriberQueue<DeviceStateSnapshot>.Capacity;

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
    private readonly FeedHandler handler = new();
    private readonly Guid instance = Guid.NewGuid();

    private FeedingInstanceRuntime runtime = null!;
    private EnvelopeCluster cluster = null!;
    private IPoolSupervisorGrain supervisor = null!;
    private FeedReplica first = null!;
    private FeedReplica second = null!;

    public async ValueTask InitializeAsync()
    {
        runtime = new FeedingInstanceRuntime(handler, clock);
        cluster = await EnvelopeCluster.StartAsync(_ => { }, _ => { }, lifecycle: new PoolLifecycle(runtime, new ScriptedInstanceSpecs(), "build-1"), runtimeClock: clock);
        first = new FeedReplica(await cluster.ClientAsync(), instance);
        second = new FeedReplica(await cluster.ClientAsync(), instance);
        supervisor = first.Client.GetGrain<IPoolSupervisorGrain>(EnvelopeCluster.PoolId);
        await first.StartAsync();
        await second.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await first.DisposeAsync();
        await second.DisposeAsync();
        await cluster.DisposeAsync();
    }

    private static DesiredInstances Set(Guid id) => new([new DesiredInstance(id, new InstanceBuild("fixture.plugin", "sha", null, 1))]);

    private async Task StartedAndObservedAsync()
    {
        await supervisor.Ensure(Set(instance)).WaitAsync(Guard);
        (await supervisor.Operate(instance, new InstanceOperation.Start()).WaitAsync(Guard)).Should().BeOfType<OperatorAnswer.Accepted>();
        await ObserveAsync();
    }

    private async Task ObserveAsync()
    {
        var observed = await supervisor.Observe().WaitAsync(Guard);
        first.Observe(observed);
        second.Observe(observed);
    }

    private async Task GoneAsync()
    {
        while ((await supervisor.Observe()).Instances.Count > 0)
        {
            await Task.Yield();
        }
    }

    private async Task<OperatorAnswer> OperateAsync(InstanceOperation operation) =>
        await supervisor.Operate(instance, operation).WaitAsync(Guard);

    [Fact]
    public async Task States_from_two_backend_replicas_reach_one_handler_one_at_a_time_coalesced_per_device_and_in_order()
    {
        await StartedAndObservedAsync();
        handler.Hold();
        var perDevice = Capacity + 100;

        await Task.WhenAll(
            Task.Run(async () =>
            {
                for (var sequence = 0; sequence < perDevice; sequence++)
                {
                    await first.PublishAsync(DeviceA, sequence);
                }
            }),
            Task.Run(async () =>
            {
                for (var sequence = 0; sequence < perDevice; sequence++)
                {
                    await second.PublishAsync(DeviceB, sequence);
                }
            })).WaitAsync(Guard);
        await handler.WhenArrived(2 * perDevice).WaitAsync(Guard);
        handler.Release();
        await handler.WhenSeen(DeviceA, perDevice - 1);
        await handler.WhenSeen(DeviceB, perDevice - 1);

        handler.Overlapped.Should().BeFalse();
        var seen = handler.Seen;
        seen.Count.Should().BeLessThanOrEqualTo(Capacity + 2, "the handler held one snapshot and the queue holds at most its capacity, a new source apart");
        foreach (var device in new[] { DeviceA, DeviceB })
        {
            seen.Where(entry => entry.Device == device).Select(entry => entry.Sequence).Should().BeInAscendingOrder().And.EndWith(perDevice - 1);
        }
    }

    [Fact]
    public async Task A_device_whose_states_two_replicas_send_in_turn_reaches_the_handler_in_the_order_they_were_sent()
    {
        await StartedAndObservedAsync();

        for (var sequence = 0; sequence < 20; sequence++)
        {
            await (sequence % 2 == 0 ? first : second).PublishAsync(DeviceA, sequence);
            await handler.WhenArrived(sequence + 1);
        }

        await handler.WhenSeenCount(20);
        handler.Seen.Select(entry => entry.Sequence).Should().Equal(Enumerable.Range(0, 20));
    }

    [Fact]
    public async Task A_state_ingested_on_one_replica_reaches_the_handler_once()
    {
        await StartedAndObservedAsync();

        await first.PublishAsync(DeviceA, 1);
        await handler.WhenSeen(DeviceA, 1);
        await first.PublishAsync(DeviceA, 2);
        await handler.WhenSeen(DeviceA, 2);

        handler.Arrived.Should().Be(2);
        handler.Seen.Should().Equal([(DeviceA, 1), (DeviceA, 2)]);
    }

    [Fact]
    public async Task A_subscription_made_after_the_start_receives_the_next_state_without_any_new_observation()
    {
        runtime.SubscribesAtStart = false;
        await StartedAndObservedAsync();
        await first.PublishAsync(DeviceA, 1);
        await handler.WhenArrived(1);

        runtime.SubscribeLate(instance);
        await second.PublishAsync(DeviceA, 2);

        await handler.WhenSeen(DeviceA, 2);
        handler.Seen.Should().Equal([(DeviceA, 2)]);
    }

    [Fact]
    public async Task A_restarted_instance_subscribes_again_and_gets_the_next_state()
    {
        await StartedAndObservedAsync();
        await first.PublishAsync(DeviceA, 1);
        await handler.WhenSeen(DeviceA, 1);

        (await OperateAsync(new InstanceOperation.Reload())).Should().BeOfType<OperatorAnswer.Accepted>();
        await ObserveAsync();
        await second.PublishAsync(DeviceA, 2);

        await handler.WhenSeen(DeviceA, 2);
        handler.Seen.Should().Equal([(DeviceA, 1), (DeviceA, 2)]);
    }

    [Fact]
    public async Task A_state_sent_while_the_instance_is_stopped_is_dropped_and_the_next_one_after_it_starts_again_arrives()
    {
        await StartedAndObservedAsync();
        await supervisor.Ensure(new DesiredInstances([])).WaitAsync(Guard);
        await GoneAsync().WaitAsync(Guard);

        var publish = () => first.PublishAsync(DeviceA, 1);
        await publish.Should().NotThrowAsync();
        await handler.WhenArrived(1);
        await supervisor.Ensure(Set(instance)).WaitAsync(Guard);
        (await OperateAsync(new InstanceOperation.Start())).Should().BeOfType<OperatorAnswer.Accepted>();
        await ObserveAsync();
        await second.PublishAsync(DeviceA, 2);

        await handler.WhenSeen(DeviceA, 2);
        handler.Seen.Should().Equal([(DeviceA, 2)]);
    }

    private sealed class FeedReplica(IClusterClient client, Guid instance) : IAsyncDisposable
    {
        private readonly PluginDeviceOwnershipIndex ownership = Owned(instance);
        private readonly InfrastructureDeviceStateFeed state = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        private readonly InfrastructureTypedDeviceStateFeed typed = new(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        private PooledFeedForwarder? forwarder;

        public IClusterClient Client { get; } = client;

        public PooledProxies Proxies { get; } = new(
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
                new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
                versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)),
            () => throw new InvalidOperationException("No proxy is built in this test."),
            new FixedPluginConfig(),
            TimeProvider.System);

        public Task StartAsync()
        {
            var callers = new GrainPoolCallers(EnvelopeCluster.ClientsOf(Client), new PooledBindings(), "backend-test", TimeProvider.System);
            forwarder = new PooledFeedForwarder(state, typed, Proxies, new AllTypesFeedScopes(), ownership, callers, NullLogger<PooledFeedForwarder>.Instance);
            return forwarder.StartAsync(CancellationToken.None);
        }

        public void Observe(PoolObserved observed) => Proxies.Apply(EnvelopeCluster.PoolId, observed);

        public Task PublishAsync(Guid device, int sequence) =>
            state.PublishAsync(new DeviceStateSnapshot(device, Source(device), $$"""{"n":{{sequence}}}""", DateTimeOffset.UnixEpoch.AddSeconds(sequence), null), CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            if (forwarder is not null)
            {
                await forwarder.StopAsync(CancellationToken.None);
            }
        }

        private static string Source(Guid device) => "source-" + device.ToString("N")[^2..];

        private static PluginDeviceOwnershipIndex Owned(Guid instance)
        {
            var owned = new FakeDeviceView();
            var index = owned.Index;
            owned.Own(Source(DeviceA), new OwnedDevice(instance, DeviceA, "Lock"));
            owned.Own(Source(DeviceB), new OwnedDevice(instance, DeviceB, "Lock"));
            return index;
        }
    }
}
