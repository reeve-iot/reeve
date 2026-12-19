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

    private const string Type = "fixture.plugin";

    private readonly Guid instance = Guid.NewGuid();
    private readonly PluginDeviceOwnershipIndex ownership = new();
    private readonly InfrastructureDeviceStateFeed stateFeed = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);
    private readonly InfrastructureTypedDeviceStateFeed typedFeed = new(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
    private readonly Dictionary<string, (Orleans.IClusterClient Client, RecordingFeedGrains Grains)> entries = [];
    private readonly PooledProxies proxies;
    private readonly PooledFeedScopes scopes;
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
        scopes = new ScriptedScopes();
        forwarder = new PooledFeedForwarder(stateFeed, typedFeed, proxies, scopes, ownership, callers, NullLogger<PooledFeedForwarder>.Instance);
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

    private void Observe(string pool, params Guid[] running) => ObserveTyped(pool, Type, running);

    private void ObserveTyped(string pool, string pluginTypeId, params Guid[] running)
    {
        PoolOf(pool);
        proxies.Apply(pool, new PoolObserved(
            1, "build",
            [.. running.Select(id => new ObservedInstance(id, 1, new InstanceState.Running([], new InstanceBuild(pluginTypeId, "sha", "digest", 1), ReadOnlyMemory<byte>.Empty, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), 1)))],
            new ObservationStamp(Guid.Empty, 1, entries.Count)));
    }

    private static DeviceStateSnapshot State(string json = """{"on":true}""") => new(Device, Source, json, DateTimeOffset.UnixEpoch, null);

    private static readonly Guid StampSource = Guid.Parse("00000000-0000-0000-0000-0000000000c5");

    private Task PublishTypedAsync(string deviceType = "Lock", long version = 1) =>
        typedFeed.PublishAsync(
            new TypedDeviceSnapshot(Device, Source, deviceType, true, new Dictionary<string, JsonElement> { ["level"] = JsonElement.Parse("3") }, DateTimeOffset.UnixEpoch),
            new Dictionary<string, Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue?>(),
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(StampSource, version),
            CancellationToken.None);

    [Fact]
    public async Task A_state_the_replica_ingests_reaches_the_grain_of_a_running_instance_as_one_state_delivery_with_its_members()
    {
        Foreign();
        Observe(Pool, instance);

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
    public async Task A_typed_state_reaches_the_grain_as_a_typed_delivery_with_its_properties_and_its_version()
    {
        Foreign();
        Observe(Pool, instance);

        await PublishTypedAsync(version: 7);

        var (_, delivery) = pools[Pool].Fed.Should().ContainSingle().Which;
        delivery.Channel.Should().Be(FeedChannel.Typed);
        var wire = JsonSerializer.Deserialize(delivery.Payload.Span, PoolFeedJson.Default.TypedSnapshotWire)!;
        wire.DeviceType.Should().Be("Lock");
        wire.Properties["level"].GetInt32().Should().Be(3);
        wire.StampSourceId.Should().Be(StampSource);
        wire.Version.Should().Be(7);
    }

    [Fact]
    public async Task Both_channels_go_to_every_running_instance_whether_or_not_it_subscribed()
    {
        Foreign();
        var second = Guid.NewGuid();
        Observe(Pool, instance, second);

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await PublishTypedAsync();

        pools[Pool].Fed.Select(fed => (fed.Instance, fed.Delivery.Channel)).Should().BeEquivalentTo(
        [
            (instance, FeedChannel.State),
            (second, FeedChannel.State),
            (instance, FeedChannel.Typed),
            (second, FeedChannel.Typed),
        ]);
    }

    [Fact]
    public async Task An_instance_that_is_not_running_gets_nothing()
    {
        Foreign();
        PoolOf(Pool);
        proxies.Apply(Pool, new PoolObserved(1, "build", [new ObservedInstance(instance, 0, new InstanceState.Starting())], new ObservationStamp(Guid.Empty, 1, 1)));

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await PublishTypedAsync();

        pools[Pool].Fed.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_of_a_type_the_backend_grants_no_devices_read_gets_nothing()
    {
        Foreign();
        ((ScriptedScopes)scopes).Grant(Type, null);
        Observe(Pool, instance);

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await PublishTypedAsync();

        pools[Pool].Fed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_of_the_instance_itself_is_delivered_whatever_the_granted_device_types()
    {
        ownership.Upsert(Source, new OwnedDevice(instance, Device, "Lock"));
        ((ScriptedScopes)scopes).Grant(Type, PluginDeviceTypeScope.NoTypes);
        Observe(Pool, instance);

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await PublishTypedAsync("Climate");

        pools[Pool].Fed.Select(fed => fed.Delivery.Channel).Should().BeEquivalentTo([FeedChannel.State, FeedChannel.Typed]);
    }

    [Theory]
    [InlineData("Lock", true)]
    [InlineData("Climate", false)]
    public async Task A_device_of_another_instance_is_delivered_when_its_type_is_among_the_granted_types(string deviceType, bool delivered)
    {
        Foreign(deviceType);
        ((ScriptedScopes)scopes).Grant(Type, PluginDeviceTypeScope.FromNames(["Lock"]));
        Observe(Pool, instance);

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await PublishTypedAsync(deviceType);

        pools[Pool].Fed.Count.Should().Be(delivered ? 2 : 0);
    }

    [Fact]
    public async Task An_instance_granted_no_device_type_gets_only_its_own_devices()
    {
        Foreign();
        ((ScriptedScopes)scopes).Grant(Type, PluginDeviceTypeScope.NoTypes);
        Observe(Pool, instance);

        await stateFeed.PublishAsync(State(), CancellationToken.None);

        pools[Pool].Fed.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_types_of_one_pool_are_admitted_by_their_own_scopes()
    {
        Foreign("Climate");
        var other = Guid.NewGuid();
        ((ScriptedScopes)scopes).Grant("other.plugin", PluginDeviceTypeScope.FromNames(["Climate"]));
        ((ScriptedScopes)scopes).Grant(Type, PluginDeviceTypeScope.FromNames(["Lock"]));
        PoolOf(Pool);
        proxies.Apply(Pool, new PoolObserved(1, "build",
            [
                new ObservedInstance(instance, 1, Running(Type)),
                new ObservedInstance(other, 1, Running("other.plugin")),
            ], new ObservationStamp(Guid.Empty, 1, 1)));

        await stateFeed.PublishAsync(State(), CancellationToken.None);

        pools[Pool].Fed.Select(fed => fed.Instance).Should().Equal(other);
    }

    [Fact]
    public async Task A_device_the_replica_does_not_know_is_delivered_to_nobody()
    {
        Observe(Pool, instance);

        await stateFeed.PublishAsync(new DeviceStateSnapshot(Guid.NewGuid(), "0xunknown", "{}", DateTimeOffset.UnixEpoch, null), CancellationToken.None);

        pools[Pool].Fed.Should().BeEmpty();
    }

    [Fact]
    public async Task One_state_reaches_the_running_instances_of_every_pool_the_replica_observes()
    {
        Foreign();
        var other = Guid.NewGuid();
        Observe(Pool, instance);
        Observe("pool-b", other);

        await stateFeed.PublishAsync(State(), CancellationToken.None);

        pools.Values.SelectMany(grains => grains.Fed).Select(fed => fed.Instance).Should().BeEquivalentTo([instance, other]);
    }

    [Fact]
    public async Task A_pool_that_is_not_connected_drops_the_state_without_a_call_and_the_other_instances_still_get_it()
    {
        Foreign();
        var reachable = Guid.NewGuid();
        Observe(DownPool, Guid.NewGuid());
        Observe(Pool, reachable);

        var publish = () => stateFeed.PublishAsync(State(), CancellationToken.None);

        await publish.Should().NotThrowAsync();
        pools[Pool].Fed.Select(fed => fed.Instance).Should().Equal(reachable);
        pools[DownPool].Fed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_sent_in_order_reaches_the_grain_in_the_order_it_was_ingested_with_rising_sequence_numbers()
    {
        Foreign();
        Observe(Pool, instance);

        for (var sequence = 0; sequence < 50; sequence++)
        {
            await stateFeed.PublishAsync(State($$"""{"n":{{sequence}}}"""), CancellationToken.None);
        }

        var fed = pools[Pool].Fed;
        fed.Select(entry => JsonSerializer.Deserialize(entry.Delivery.Payload.Span, PoolFeedJson.Default.StateSnapshotWire)!.StateJson)
            .Should().Equal(Enumerable.Range(0, 50).Select(sequence => $$"""{"n":{{sequence}}}"""));
        fed.Select(entry => entry.Delivery.Sequence).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        fed.Select(entry => entry.Delivery.Sender).Distinct().Should().ContainSingle().Which.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task A_stopped_forwarder_sends_nothing()
    {
        Foreign();
        Observe(Pool, instance);
        await forwarder.StopAsync(CancellationToken.None);

        await stateFeed.PublishAsync(State(), CancellationToken.None);
        await PublishTypedAsync();

        pools[Pool].Fed.Should().BeEmpty();
    }

    private static InstanceState.Running Running(string pluginTypeId) =>
        new([], new InstanceBuild(pluginTypeId, "sha", "digest", 1), ReadOnlyMemory<byte>.Empty, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), 1);

    private sealed class ScriptedScopes() : PooledFeedScopes(Substitute.For<Reeve.Cluster.IClusterGenerations>(), null!)
    {
        private readonly Dictionary<string, PluginDeviceTypeScope?> granted = new(StringComparer.Ordinal);

        public void Grant(string pluginTypeId, PluginDeviceTypeScope? scope) => granted[pluginTypeId] = scope;

        public override PluginDeviceTypeScope? Of(string pluginTypeId) => granted.TryGetValue(pluginTypeId, out var scope) ? scope : PluginDeviceTypeScope.AllTypes;
    }

    private sealed class RecordingFeedGrains : IPoolGrains
    {
        public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request) => Task.FromResult<CallResult>(new CallResult.NotRunning());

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
