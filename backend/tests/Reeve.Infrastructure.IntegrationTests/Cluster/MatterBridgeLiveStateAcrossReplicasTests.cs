using System.Collections.Frozen;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.IntegrationTests.Cluster;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Cluster;

[Collection("RedisIntegration")]
public sealed class MatterBridgeLiveStateAcrossReplicasTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private const string BridgeSystemUser = "11111111-1111-1111-1111-111111111111";
    private readonly List<IConnectionMultiplexer> connections = [];
    private readonly List<RedisClusterBus> buses = [];

    [Fact]
    public async Task A_state_change_ingested_on_the_non_owner_reaches_the_owners_bridge_session_within_the_bound()
    {
        var deviceId = Guid.NewGuid();
        var owner = ReadFor(deviceId, exposed: true);
        var ownerRead = owner.Access;
        var (ownerBus, _) = await NewBusAsync("owner");
        var (ingestBus, _) = await NewBusAsync("ingest");
        var ingestClient = ClientAnswering(new MatterBridgeLinkHolder(MatterBridgeHolderKind.Elsewhere, "owner"));

        var ownerLiveRelay = new MatterBridgeLiveStateRelay(ownerBus, NullLogger<MatterBridgeLiveStateRelay>.Instance);
        var ingestLiveRelay = new MatterBridgeLiveStateRelay(ingestBus, NullLogger<MatterBridgeLiveStateRelay>.Instance);
        await using var ownerLink = BuildLink(ownerRead, owner.Generations, new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance), ownerLiveRelay);
        var frames = new List<MatterBridgeStateMessage>();
        var firstFrame = new TaskCompletionSource<MatterBridgeStateMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFrame = new TaskCompletionSource<MatterBridgeStateMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ownerLink.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind != MatterBridgeCommandKinds.State || payload is not MatterBridgeStateMessage message) return;
            lock (frames) frames.Add(message);
            if (frames.Count == 1) firstFrame.TrySetResult(message);
            if (frames.Count == 2) secondFrame.TrySetResult(message);
        });
        await ownerLink.RefreshExposureGateForTestAsync(CancellationToken.None);
        await ownerLink.StartAsync(CancellationToken.None);
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var ingestFeed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var ingestRead = ReadFor(deviceId, exposed: true);
        var factory = HostServicesFactory(ingestRead.Access);
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Guid.Parse(BridgeSystemUser));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var forwarder = new MatterBridgeLiveStateForwarder(
            ingestFeed, NewEventFeed(), ingestLiveRelay, new LocalMatterBridgeButtonPressRelay(), NewIdentity("ingest"), TestDomainMetrics.Create(), Substitute.For<IMatterBridgeLinkGate>(), Substitute.For<IMatterBridgeIntegrationHost>(), ingestClient, ingestRead.Generations,
            Substitute.For<IClusterScopeAccessor>(), new MatterBridgeStateSignal(), factory, resolver, time,
            NullLogger<MatterBridgeLiveStateForwarder>.Instance);
        await forwarder.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => ingestRead.VisibleReadCount() >= 1 && ingestRead.MetadataReadCount() >= 1);
        var captured = DateTimeOffset.UtcNow;
        var on = State(true);
        await ingestFeed.PublishAsync(Snapshot(deviceId, captured), on,
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(deviceId, 1), CancellationToken.None);
        var first = await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        first.LogicalDeviceId.Should().Be(deviceId.ToString());
        CanonicalStateEquality.AreSame(on, first.CanonicalState).Should().BeTrue();
        first.SequenceNumber.Should().BePositive();

        await ingestFeed.PublishAsync(Snapshot(deviceId, captured.AddMilliseconds(10)), on,
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(deviceId, 1), CancellationToken.None);
        await Task.Delay(100);
        lock (frames) frames.Should().ContainSingle();

        var changed = State(false);
        await ingestFeed.PublishAsync(Snapshot(deviceId, captured.AddMilliseconds(20)), changed,
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(deviceId, 2), CancellationToken.None);
        var second = await secondFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        second.SequenceNumber.Should().BeGreaterThan(first.SequenceNumber);

        await forwarder.StopAsync(CancellationToken.None);
        ownerLiveRelay.Dispose();
        ingestLiveRelay.Dispose();
    }

    [Fact]
    public async Task An_unexposed_device_ingested_on_the_non_owner_sends_nothing()
    {
        var deviceId = Guid.NewGuid();
        var owner = ReadFor(deviceId, exposed: true);
        var ownerRead = owner.Access;
        var (ownerBus, _) = await NewBusAsync("unexposed-owner");
        var (ingestBus, _) = await NewBusAsync("unexposed-ingest");
        var ingestClient = ClientAnswering(new MatterBridgeLinkHolder(MatterBridgeHolderKind.Elsewhere, "owner"));

        var ownerLiveRelay = new MatterBridgeLiveStateRelay(ownerBus, NullLogger<MatterBridgeLiveStateRelay>.Instance);
        var ingestLiveRelay = new MatterBridgeLiveStateRelay(ingestBus, NullLogger<MatterBridgeLiveStateRelay>.Instance);
        await using var ownerLink = BuildLink(ownerRead, owner.Generations, new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance), ownerLiveRelay);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ownerLink.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State && payload is MatterBridgeStateMessage message) frames.Add(message);
        });
        await ownerLink.RefreshExposureGateForTestAsync(CancellationToken.None);
        await ownerLink.StartAsync(CancellationToken.None);
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var relayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var receivedOnOwner = ownerLiveRelay.Subscribe((_, _) => { relayed.TrySetResult(); return Task.CompletedTask; });

        var ingestFeed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var ingestRead = ReadFor(deviceId, exposed: false);
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Guid.Parse(BridgeSystemUser));
        await using var forwarder = new MatterBridgeLiveStateForwarder(
            ingestFeed, NewEventFeed(), ingestLiveRelay, new LocalMatterBridgeButtonPressRelay(), NewIdentity("ingest"), TestDomainMetrics.Create(), Substitute.For<IMatterBridgeLinkGate>(), Substitute.For<IMatterBridgeIntegrationHost>(), ingestClient, ingestRead.Generations,
            Substitute.For<IClusterScopeAccessor>(), new MatterBridgeStateSignal(), HostServicesFactory(ingestRead.Access), resolver,
            new FakeTimeProvider(DateTimeOffset.UtcNow), NullLogger<MatterBridgeLiveStateForwarder>.Instance);
        await forwarder.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => ingestRead.VisibleReadCount() >= 1 && ingestRead.MetadataReadCount() >= 1);
        await Task.Delay(30);
        await ingestFeed.PublishAsync(Snapshot(deviceId, DateTimeOffset.UtcNow), State(true), new(deviceId, 1), CancellationToken.None);
        await Task.Delay(150);
        relayed.Task.IsCompleted.Should().BeFalse("the publisher's cached exposure set excludes this device");
        ingestRead.VisibleReadCount().Should().BeGreaterThan(0);
        ingestRead.MetadataReadCount().Should().BeGreaterThan(0);
        frames.Should().BeEmpty();

        await forwarder.StopAsync(CancellationToken.None);
        ownerLiveRelay.Dispose();
        ingestLiveRelay.Dispose();
    }

    [Fact]
    public async Task With_no_link_holder_the_non_owner_publishes_nothing()
    {
        var (bus, _) = await NewBusAsync("idle");
        var feed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var received = 0;
        var watchRedis = await redisFixture.ConnectAsync();
        connections.Add(watchRedis);
        var watchBus = new RedisClusterBus(watchRedis, new StubReplicaIdentity("watch"), TestDomainMetrics.Create(), NullLogger<RedisClusterBus>.Instance);
        buses.Add(watchBus);
        using var observer = watchBus.Subscribe<MatterBridgeLiveStateRelay.MatterBridgeLiveStateHint>(
            ClusterChannels.MatterBridgeLiveState, (_, _) => { Interlocked.Increment(ref received); return Task.CompletedTask; });
        var deviceId = Guid.NewGuid();
        var read = ReadFor(deviceId, exposed: true);
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Guid.Parse(BridgeSystemUser));
        await using var forwarder = new MatterBridgeLiveStateForwarder(feed, NewEventFeed(), new MatterBridgeLiveStateRelay(bus, NullLogger<MatterBridgeLiveStateRelay>.Instance),
            new LocalMatterBridgeButtonPressRelay(), NewIdentity("idle"), TestDomainMetrics.Create(), Substitute.For<IMatterBridgeLinkGate>(), Substitute.For<IMatterBridgeIntegrationHost>(), ClientAnswering(MatterBridgeLinkHolder.None), read.Generations,
            Substitute.For<IClusterScopeAccessor>(), new MatterBridgeStateSignal(), HostServicesFactory(read.Access), resolver, new FakeTimeProvider(DateTimeOffset.UtcNow),
            NullLogger<MatterBridgeLiveStateForwarder>.Instance);
        await forwarder.StartAsync(CancellationToken.None);
        await Task.Delay(150);
        received.Should().Be(0);
        read.VisibleReadCount().Should().Be(0);
        await feed.PublishAsync(Snapshot(deviceId, DateTimeOffset.UtcNow), State(true), new(deviceId, 1), CancellationToken.None);
        await Task.Delay(150);
        received.Should().Be(0);
    }


    [Fact]
    public async Task A_button_press_ingested_on_the_non_owner_reaches_the_owners_bridge_session_exactly_once()
    {
        await using var world = await NewPressWorldAsync(MatterBridgeHolderKind.Elsewhere);

        await world.IngestEvents.PublishAsync(PressOf(world.DeviceId, 3, DateTimeOffset.UtcNow), CancellationToken.None);
        await WaitUntilAsync(() => world.Frames.Count == 1);
        await Task.Delay(PressSettle);

        world.Frames.Should().ContainSingle().Which.CanonicalState["scenecontroller.button"]!.Number.Should().Be(3);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task One_press_published_on_both_replicas_feeds_reaches_the_bridge_once_in_either_order(bool occurrenceNamed, bool ownerFirst)
    {
        await using var world = await NewPressWorldAsync(MatterBridgeHolderKind.Elsewhere);
        var press = PressOf(world.DeviceId, 4, occurrenceNamed ? DateTimeOffset.UtcNow : null);

        await PublishOnBothAsync(world, press, ownerFirst, expectedFrames: 1);

        world.Frames.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_identical_payload_named_presses_ingested_on_both_replicas_reach_the_bridge_twice(bool ownerFirst)
    {
        await using var world = await NewPressWorldAsync(MatterBridgeHolderKind.Elsewhere);
        var press = PressOf(world.DeviceId, 4);

        for (var round = 1; round <= 2; round++)
            await PublishOnBothAsync(world, press, ownerFirst, expectedFrames: round);

        world.Frames.Should().HaveCount(2);
    }

    private static async Task PublishOnBothAsync(PressWorld world, DeviceEventSnapshot press, bool ownerFirst, int expectedFrames)
    {
        var (first, second) = ownerFirst ? (world.OwnerEvents, world.IngestEvents) : (world.IngestEvents, world.OwnerEvents);
        await first.PublishAsync(press, CancellationToken.None);
        await WaitUntilAsync(() => world.Frames.Count >= expectedFrames);
        await second.PublishAsync(press, CancellationToken.None);
        await Task.Delay(PressSettle);
    }

    [Fact]
    public async Task With_no_link_holder_a_press_on_a_non_owner_publishes_nothing()
    {
        await using var world = await NewPressWorldAsync(MatterBridgeHolderKind.None);

        await world.IngestEvents.PublishAsync(PressOf(world.DeviceId, 3, DateTimeOffset.UtcNow), CancellationToken.None);
        await Task.Delay(PressSettle);

        world.Frames.Should().BeEmpty();
        world.PublishesObserved.Should().Be(0);
    }

    private static readonly TimeSpan PressSettle = TimeSpan.FromMilliseconds(600);

    private sealed class PressWorld : IAsyncDisposable
    {
        public required Guid DeviceId { get; init; }
        public required InfrastructureDeviceEventFeed OwnerEvents { get; init; }
        public required InfrastructureDeviceEventFeed IngestEvents { get; init; }
        public required MatterBridgeIntegrationHost.RunningLink OwnerLink { get; init; }
        public required MatterBridgeLiveStateForwarder Forwarder { get; init; }
        public required List<MatterBridgeStateMessage> Frames { get; init; }
        public required Func<int> ObservedPublishes { get; init; }
        public int PublishesObserved => ObservedPublishes();

        public async ValueTask DisposeAsync()
        {
            await Forwarder.DisposeAsync();
            await OwnerLink.DisposeAsync();
        }
    }

    private async Task<PressWorld> NewPressWorldAsync(MatterBridgeHolderKind holder)
    {
        var deviceId = Guid.NewGuid();
        var (ownerBus, _) = await NewBusAsync("owner");
        var (ingestBus, _) = await NewBusAsync("ingest");
        var (watchBus, _) = await NewBusAsync("watch");
        var observed = 0;
        buses.Add(watchBus);
        watchBus.Subscribe<MatterBridgeButtonPress>(ClusterChannels.MatterBridgeButtonPress, (_, _) => { Interlocked.Increment(ref observed); return Task.CompletedTask; });

        var owner = ReadFor(deviceId, exposed: true, deviceType: "SceneController");
        var ownerEvents = NewEventFeed();
        var ownerLink = BuildLink(owner.Access, owner.Generations, new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new LocalMatterBridgeLiveStateRelay(), new MatterBridgeButtonPressRelay(ownerBus, NullLogger<MatterBridgeButtonPressRelay>.Instance),
            clustered: true, ownerEvents);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ownerLink.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State && payload is MatterBridgeStateMessage message) lock (frames) frames.Add(message);
        });
        await ownerLink.RefreshExposureGateForTestAsync(CancellationToken.None);
        await ownerLink.StartAsync(CancellationToken.None);
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var ingest = ReadFor(deviceId, exposed: true, deviceType: "SceneController");
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Guid.Parse(BridgeSystemUser));
        var ingestEvents = NewEventFeed();
        var forwarder = new MatterBridgeLiveStateForwarder(
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance), ingestEvents,
            new LocalMatterBridgeLiveStateRelay(), new MatterBridgeButtonPressRelay(ingestBus, NullLogger<MatterBridgeButtonPressRelay>.Instance),
            NewIdentity("ingest"), TestDomainMetrics.Create(), Substitute.For<IMatterBridgeLinkGate>(), Substitute.For<IMatterBridgeIntegrationHost>(),
            ClientAnswering(new MatterBridgeLinkHolder(holder, holder == MatterBridgeHolderKind.None ? null : "owner")), ingest.Generations,
            Substitute.For<IClusterScopeAccessor>(), new MatterBridgeStateSignal(), HostServicesFactory(ingest.Access), resolver,
            TimeProvider.System, NullLogger<MatterBridgeLiveStateForwarder>.Instance);
        await forwarder.StartAsync(CancellationToken.None);
        if (holder == MatterBridgeHolderKind.Elsewhere)
            await WaitUntilAsync(() => ingest.VisibleReadCount() >= 1 && ingest.MetadataReadCount() >= 1);
        await Task.Delay(50);
        return new PressWorld
        {
            DeviceId = deviceId, OwnerEvents = ownerEvents, IngestEvents = ingestEvents, OwnerLink = ownerLink,
            Forwarder = forwarder, Frames = frames, ObservedPublishes = () => Volatile.Read(ref observed),
        };
    }

    private static DeviceEventSnapshot PressOf(Guid id, int button, DateTimeOffset? observedAt = null) => new(
        id, DeviceEventTypeTokens.ButtonSingleClick, new DeviceEventPayload(ButtonIndex: button), DateTimeOffset.UtcNow, null, observedAt);

    public async ValueTask InitializeAsync()
    {
        var redis = await redisFixture.ConnectAsync();
        connections.Add(redis);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var bus in buses) bus.Dispose();
        foreach (var connection in connections) connection.Dispose();
        await Task.CompletedTask;
    }

    private async Task<(RedisClusterBus Bus, IConnectionMultiplexer Redis)> NewBusAsync(string id)
    {
        var redis = await redisFixture.ConnectAsync();
        connections.Add(redis);
        var bus = new RedisClusterBus(redis, new StubReplicaIdentity(id), TestDomainMetrics.Create(), NullLogger<RedisClusterBus>.Instance);
        buses.Add(bus);
        return (bus, redis);
    }

    private static InfrastructureDeviceEventFeed NewEventFeed() =>
        new(NullLogger<InfrastructureDeviceEventFeed>.Instance);

    private static ReplicaProcessIdentity NewIdentity(string replicaId) => new(new StubReplicaIdentity(replicaId));

    private static IMatterBridgeLinkClient ClientAnswering(MatterBridgeLinkHolder holder)
    {
        var client = Substitute.For<IMatterBridgeLinkClient>();
        client.FindHolderAsync(Arg.Any<CancellationToken>()).Returns(holder);
        return client;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline) await Task.Delay(10);
        predicate().Should().BeTrue();
    }

    private static MatterBridgeIntegrationHost.RunningLink BuildLink(IDeviceReadAccess read, IClusterGenerations generations,
        InfrastructureTypedDeviceStateFeed feed, IMatterBridgeLiveStateRelay relay, IMatterBridgeButtonPressRelay? pressRelay = null,
        bool clustered = false, InfrastructureDeviceEventFeed? eventFeed = null)
    {
        var events = eventFeed ?? new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var scenes = Substitute.For<ISceneControlAccess>();
        scenes.WithSceneServiceAsync(Arg.Any<Func<ISceneService, CancellationToken, Task<IReadOnlyCollection<Reeve.Contracts.Scenes.SceneSummary>>>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyCollection<Reeve.Contracts.Scenes.SceneSummary>>([]));
        return new MatterBridgeIntegrationHost.RunningLink(
            new MatterBridgeOptions(true, "integration", Guid.Parse(BridgeSystemUser)), new TestHostServices(read, scenes),
            Substitute.For<IServiceScopeFactory>(), clock, null!, events, feed, relay, pressRelay ?? new LocalMatterBridgeButtonPressRelay(),
            Substitute.For<IMatterBridgeLiveStateReader>(), generations, Substitute.For<IClusterScopeAccessor>(),
            clustered, () => { }, () => true, TestDomainMetrics.Create(), _ => Task.CompletedTask,
            new RecordingSession(), NullLogger<MatterBridgeIntegrationHost.RunningLink>.Instance);
    }

    private static (IDeviceReadAccess Access, Func<int> VisibleReadCount, Func<int> MetadataReadCount, IClusterGenerations Generations) ReadFor(
        Guid deviceId, bool exposed, string deviceType = "Light")
    {
        var read = Substitute.For<IDeviceReadAccess>();
        var visibleReadCount = 0;
        read.GetVisibleDevicesForUserAsync(Guid.Parse(BridgeSystemUser), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref visibleReadCount);
                return Task.FromResult<IReadOnlyCollection<Reeve.Contracts.Devices.DeviceSummary>>([new Reeve.Contracts.Devices.DeviceSummary
                {
                    Id = deviceId,
                    SourceId = "source",
                    FriendlyName = "lamp",
                    DeviceType = deviceType,
                    Availability = "Online",
                    RoomId = null,
                    RoomName = null,
                    CategoryId = null,
                    CategoryKey = null,
                    CategoryName = null,
                    CapturedAtUtc = DateTimeOffset.UtcNow,
                    LastSeenAtUtc = DateTimeOffset.UtcNow,
                    Freshness = "Fresh",
                    IsControllable = true,
                    EffectiveAccess = new Reeve.Contracts.Devices.EffectiveDeviceAccess
                    {
                        DeviceId = deviceId,
                        CanView = true,
                        CanControl = true,
                        ResolutionSource = "Role",
                        OverrideMode = null,
                        IsTimeRestricted = false,
                        IsWithinAllowedWindow = true,
                    },
                    UnmappedProperties = [],
                    Capabilities = null,
                    AvailabilityDescriptor = null,
                    CanonicalState = null,
                    PluginTypeId = null,
                    PluginDisplayName = null,
                    LocationSubject = null,
                    Silent = false,
                    RetiredAtUtc = null,
                    ReplacedByDeviceId = null,
                    ReplacedByFriendlyName = null,
                    ReplacementRemoved = false,
                    ExcludeFromAverageTemperature = false,
                    LastEvent = null,
                }]);
            });
        var store = new FakeGenerationStore();
        store.Publish(
            (MatterBridgeReconciler.Type, new MatterBridgeState(
                new MatterBridgeOptions(true, "integration", Guid.Parse(BridgeSystemUser)),
                (exposed ? [deviceId] : Array.Empty<Guid>()).ToFrozenDictionary(id => id, _ => new MatterDeviceExposure(null, null, null)),
                FrozenDictionary<Guid, MatterSceneExposure>.Empty)),
            (DeviceReconciler.Type, DeviceState.Load([new DeviceRow(deviceId, "lamp", deviceType, null, [])], 1, 0)),
            (AccessReconciler.Type, new object()),
            (PluginGrantConvergence.AggregateType, PluginGrantState.Build([], null)));
        var generations = new CountingGenerations(store);
        return (read, () => Volatile.Read(ref visibleReadCount), () => generations.Pins, generations);
    }

    private sealed class CountingGenerations(FakeGenerationStore store) : IClusterGenerations
    {
        private int pins;
        public int Pins => Volatile.Read(ref pins);
        public IGeneration? Current => store.Current;

        public IGeneration? TryPin()
        {
            Interlocked.Increment(ref pins);
            return store.TryPin();
        }
    }

    private static IPluginHostServicesFactory HostServicesFactory(IDeviceReadAccess read)
    {
        var hostServices = new TestHostServices(read, Substitute.For<ISceneControlAccess>());
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IPluginHostServices>(hostServices));
        return factory;
    }

    private static TypedDeviceSnapshot Snapshot(Guid id, DateTimeOffset timestamp) =>
        new(id, "source", "Light", true, new Dictionary<string, JsonElement>(), timestamp);

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> State(bool on) =>
        new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: on) };

    private sealed class TestHostServices(IDeviceReadAccess read, ISceneControlAccess scenes) : IPluginHostServices
    {
        public IPluginAuditSink AuditSink => Substitute.For<IPluginAuditSink>();
        public IDeviceEventSink DeviceEvents => Substitute.For<IDeviceEventSink>();
        public Microsoft.Extensions.Caching.Memory.IMemoryCache Cache => new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        public ILogger Logger => NullLogger.Instance;
        public Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry IssueRegistry => Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>();
        public IPluginDataProtector DataProtector => Substitute.For<IPluginDataProtector>();
        public string ReplicaId => "test";
        public IReadOnlyCollection<string> GrantedPermissions => [];
        public PluginDeviceTypeScope GrantedDeviceTypes => PluginDeviceTypeScope.AllTypes;
        public T? TryGet<T>() where T : class => typeof(T) == typeof(IDeviceReadAccess) ? (T)read : typeof(T) == typeof(ISceneControlAccess) ? (T)scenes : null;
    }

    private sealed class RecordingSession : IMatterBridgeSessionChannel
    {
        public Guid SessionId { get; set; } = Guid.NewGuid();
        public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken ct = default) => ValueTask.FromResult<Guid?>(SessionId);
        public ValueTask<bool> SendCommandAsync(Reeve.Adapters.Protocol.Session.SessionEnvelope command, CancellationToken ct = default) => ValueTask.FromResult(true);
    }

}
