using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PooledFeedForwarderTests : IAsyncLifetime
{
    private const string Pool = "pool-a";
    private const string Source = "0xdevice";
    private const string DownPool = "pool-down";

    private static readonly Guid Device = Guid.Parse("00000000-0000-0000-0000-0000000000d1");

    private readonly Guid instance = Guid.NewGuid();
    private readonly PluginDeviceOwnershipIndex ownership = new();
    private readonly InfrastructureDeviceStateFeed stateFeed = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);
    private readonly InfrastructureTypedDeviceStateFeed typedFeed = new(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
    private readonly Dictionary<string, (Orleans.IClusterClient Client, RecordingFeedGrains Grains)> entries = [];
    private readonly PooledProxies proxies;
    private readonly PooledFeedForwarder forwarder;

    public PooledFeedForwarderTests()
    {
        var clients = Substitute.For<IPoolClients>();
        clients.For(Arg.Any<string>()).Returns(call => call.Arg<string>() == DownPool
            ? new PoolClientResult.NotConnected("down")
            : new PoolClientResult.Connected(PoolOf(call.Arg<string>()).Client));
        var callers = new GrainPoolCallers(clients, new PooledBindings(), TimeProvider.System, factory => entries.Values.Single(entry => ReferenceEquals(entry.Client, factory)).Grains);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
        proxies = new PooledProxies(registry, () => callers, Substitute.For<Reeve.Cluster.IClusterGenerations>(), TimeProvider.System);
        forwarder = new PooledFeedForwarder(stateFeed, typedFeed, proxies, ownership, callers, NullLogger<PooledFeedForwarder>.Instance);
    }

    public async ValueTask InitializeAsync() => await forwarder.StartAsync(CancellationToken.None);

    public async ValueTask DisposeAsync() => await forwarder.StopAsync(CancellationToken.None);

    private Dictionary<string, RecordingFeedGrains> pools => entries.ToDictionary(entry => entry.Key, entry => entry.Value.Grains);

    private void Foreign(string deviceType = "Lock") => ownership.Upsert(Source, new OwnedDevice(Guid.NewGuid(), Device, deviceType));

    private (Orleans.IClusterClient Client, RecordingFeedGrains Grains) PoolOf(string pool)
    {
        lock (entries)
        {
            if (!entries.TryGetValue(pool, out var entry))
            {
                entries[pool] = entry = (Substitute.For<Orleans.IClusterClient>(), new RecordingFeedGrains());
            }

            return entry;
        }
    }

    private void Observe(string pool, params (Guid Instance, DeviceFeeds? Feeds)[] subscribed)
    {
        PoolOf(pool);
        proxies.Apply(pool, new PoolObserved(
            1, "build",
            [.. subscribed.Select(entry => new ObservedInstance(entry.Instance, 1, new InstanceState.Running([], new InstanceBuild("fixture.plugin", "sha", "digest", 1), ReadOnlyMemory<byte>.Empty, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), 1, null, entry.Feeds)))],
            new ObservationStamp(Guid.Empty, 1, entries.Count)));
    }

    private static DeviceStateSnapshot State(string json = """{"on":true}""") => new(Device, Source, json, DateTimeOffset.UnixEpoch, null);

    private static TypedDeviceSnapshot Typed(string deviceType = "Lock") =>
        new(Device, Source, deviceType, true, new Dictionary<string, JsonElement> { ["level"] = JsonElement.Parse("3") }, DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task A_state_the_replica_ingests_reaches_the_grain_of_a_subscribed_instance_as_one_state_delivery_with_its_members()
    {
        Foreign();
        Observe(Pool, (instance, new DeviceFeeds(true, false, true, [])));

        await stateFeed.PublishAsync(State(), CancellationToken.None);

        var (target, delivery) = pools[Pool].Fed.Should().ContainSingle().Which;
        target.Should().Be(instance);
        delivery.Channel.Should().Be(FeedChannel.State);
        var wire = JsonSerializer.Deserialize(delivery.Payload.Span, PoolFeedJson.Default.StateSnapshotWire)!;
        wire.LogicalDeviceId.Should().Be(Device);
        wire.SourceId.Should().Be(Source);
        wire.StateJson.Should().Be("""{"on":true}""");
    }

    [Fact]
    public async Task A_typed_state_reaches_the_grain_as_a_typed_delivery_with_its_properties()
    {
        Foreign();
        Observe(Pool, (instance, new DeviceFeeds(false, true, true, [])));

        await typedFeed.PublishAsync(Typed(), CancellationToken.None);

        var (_, delivery) = pools[Pool].Fed.Should().ContainSingle().Which;
        delivery.Channel.Should().Be(FeedChannel.Typed);
        var wire = JsonSerializer.Deserialize(delivery.Payload.Span, PoolFeedJson.Default.TypedSnapshotWire)!;
        wire.DeviceType.Should().Be("Lock");
        wire.Properties["level"].GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task An_instance_gets_the_channels_it_subscribed_to_and_no_other()
    {
        Foreign();
        var stateOnly = Guid.NewGuid();
        var typedOnly = Guid.NewGuid();
        var both = Guid.NewGuid();
        Observe(Pool, (stateOnly, new DeviceFeeds(true, false, true, [])), (typedOnly, new DeviceFeeds(false, true, true, [])), (both, new DeviceFeeds(true, true, true, [])));

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await typedFeed.PublishAsync(Typed(), CancellationToken.None);

        pools[Pool].Fed.Select(fed => (fed.Instance, fed.Delivery.Channel)).Should().BeEquivalentTo(
        [
            (stateOnly, FeedChannel.State),
            (both, FeedChannel.State),
            (typedOnly, FeedChannel.Typed),
            (both, FeedChannel.Typed),
        ]);
    }

    [Fact]
    public async Task An_instance_that_subscribed_to_nothing_and_one_that_is_not_running_get_nothing()
    {
        Foreign();
        Observe(Pool, (instance, null));

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await typedFeed.PublishAsync(Typed(), CancellationToken.None);

        pools[Pool].Fed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_of_the_instance_itself_is_delivered_whatever_the_granted_device_types()
    {
        ownership.Upsert(Source, new OwnedDevice(instance, Device, "Lock"));
        Observe(Pool, (instance, new DeviceFeeds(true, true, false, [])));

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await typedFeed.PublishAsync(Typed("Climate"), CancellationToken.None);

        pools[Pool].Fed.Select(fed => fed.Delivery.Channel).Should().BeEquivalentTo([FeedChannel.State, FeedChannel.Typed]);
    }

    [Theory]
    [InlineData("Lock", true)]
    [InlineData("Climate", false)]
    public async Task A_device_of_another_instance_is_delivered_when_its_type_is_among_the_granted_types(string deviceType, bool delivered)
    {
        Foreign(deviceType);
        Observe(Pool, (instance, new DeviceFeeds(true, true, false, ["Lock"])));

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await typedFeed.PublishAsync(Typed(deviceType), CancellationToken.None);

        pools[Pool].Fed.Count.Should().Be(delivered ? 2 : 0);
    }

    [Fact]
    public async Task An_instance_granted_no_device_type_gets_only_its_own_devices()
    {
        Foreign();
        Observe(Pool, (instance, new DeviceFeeds(true, false, false, [])));

        await stateFeed.PublishAsync(State(), CancellationToken.None);

        pools[Pool].Fed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_the_replica_does_not_know_is_delivered_to_nobody()
    {
        Observe(Pool, (instance, new DeviceFeeds(true, true, true, [])));

        await stateFeed.PublishAsync(new DeviceStateSnapshot(Guid.NewGuid(), "0xunknown", "{}", DateTimeOffset.UnixEpoch, null), CancellationToken.None);

        pools[Pool].Fed.Should().BeEmpty();
    }

    [Fact]
    public async Task One_state_reaches_the_subscribed_instances_of_every_pool_the_replica_observes()
    {
        Foreign();
        var other = Guid.NewGuid();
        Observe(Pool, (instance, new DeviceFeeds(true, false, true, [])));
        Observe("pool-b", (other, new DeviceFeeds(true, false, true, [])));

        await stateFeed.PublishAsync(State(), CancellationToken.None);

        pools.Values.SelectMany(grains => grains.Fed).Select(fed => fed.Instance).Should().BeEquivalentTo([instance, other]);
    }

    [Fact]
    public async Task A_pool_that_cannot_be_reached_drops_the_state_without_failing_the_ingest_or_the_other_instances()
    {
        Foreign();
        var reachable = Guid.NewGuid();
        Observe(DownPool, (Guid.NewGuid(), new DeviceFeeds(true, false, true, [])));
        Observe(Pool, (reachable, new DeviceFeeds(true, false, true, [])));

        var publish = () => stateFeed.PublishAsync(State(), CancellationToken.None);

        await publish.Should().NotThrowAsync();
        pools[Pool].Fed.Select(fed => fed.Instance).Should().Equal(reachable);
    }

    [Fact]
    public async Task A_state_sent_in_order_reaches_the_grain_in_the_order_it_was_ingested()
    {
        Foreign();
        Observe(Pool, (instance, new DeviceFeeds(true, false, true, [])));

        for (var sequence = 0; sequence < 50; sequence++)
        {
            await stateFeed.PublishAsync(State($$"""{"n":{{sequence}}}"""), CancellationToken.None);
        }

        pools[Pool].Fed.Select(fed => JsonSerializer.Deserialize(fed.Delivery.Payload.Span, PoolFeedJson.Default.StateSnapshotWire)!.StateJson)
            .Should().Equal(Enumerable.Range(0, 50).Select(sequence => $$"""{"n":{{sequence}}}"""));
    }

    [Fact]
    public async Task A_stopped_forwarder_sends_nothing()
    {
        Foreign();
        Observe(Pool, (instance, new DeviceFeeds(true, true, true, [])));
        await forwarder.StopAsync(CancellationToken.None);

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await typedFeed.PublishAsync(Typed(), CancellationToken.None);

        pools[Pool].Fed.Should().BeEmpty();
    }

    private sealed class RecordingFeedGrains : IPoolGrains
    {
        private readonly List<(Guid Instance, FeedDelivery Delivery)> fed = [];

        public IReadOnlyList<(Guid Instance, FeedDelivery Delivery)> Fed
        {
            get
            {
                lock (fed)
                {
                    return [.. fed];
                }
            }
        }

        public Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The forwarder makes no envelope call.");

        public Task FeedAsync(Guid instanceId, FeedDelivery delivery)
        {
            lock (fed)
            {
                fed.Add((instanceId, delivery));
            }

            return Task.CompletedTask;
        }
    }
}
