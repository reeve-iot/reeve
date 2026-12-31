using System.Collections.Frozen;
using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Link;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.IntegrationTests.Cluster;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Cluster;

public sealed class MatterBridgeLiveStateAcrossReplicasTests
{
    private static readonly Guid BridgeIdentity = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly LinkedClusterBuses buses = new();

    [Fact]
    public async Task State_changes_reported_on_another_replica_reach_the_bridge_once_each()
    {
        await using var world = await NewWorldAsync("Light");
        var captured = DateTimeOffset.UtcNow;

        await world.ReportElsewhereAsync(State(true), version: 1, captured);
        await world.ReportElsewhereAsync(State(true), version: 1, captured.AddMilliseconds(10));
        await world.ReportElsewhereAsync(State(false), version: 2, captured.AddMilliseconds(20));

        (await world.FramesAsync(2)).Select(frame => frame.CanonicalState["light.isOn"]!.Toggle).Should().Equal(true, false);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task One_press_seen_by_both_replicas_reaches_the_bridge_once_in_either_order(bool occurrenceNamed, bool holderFirst)
    {
        await using var world = await NewWorldAsync("SceneController");
        var press = PressOf(world.DeviceId, 4, occurrenceNamed ? DateTimeOffset.UtcNow : null);
        var (first, second) = holderFirst ? (world.HolderEvents, world.OtherEvents) : (world.OtherEvents, world.HolderEvents);

        await first.PublishAsync(press, CancellationToken.None);
        await world.FramesAsync(1);
        await second.PublishAsync(press, CancellationToken.None);
        await world.OtherEvents.PublishAsync(PressOf(world.DeviceId, 9, DateTimeOffset.UtcNow), CancellationToken.None);

        (await world.FramesAsync(2)).Select(frame => frame.CanonicalState["scenecontroller.button"]!.Number).Should().Equal(4, 9);
    }

    [Fact]
    public async Task Nothing_of_a_device_that_is_not_exposed_is_published_by_the_other_replica()
    {
        await using var world = await NewWorldAsync("Light");
        var unexposed = Guid.NewGuid();
        var captured = DateTimeOffset.UtcNow;

        await world.ReportElsewhereAsync(State(true), version: 1, captured, unexposed);
        await world.OtherEvents.PublishAsync(PressOf(unexposed, 4, DateTimeOffset.UtcNow), CancellationToken.None);
        await world.ReportElsewhereAsync(State(true), version: 1, captured);

        (await world.PublishedDeviceAsync()).Should().Be(world.DeviceId);
    }

    private sealed class World(
        Guid deviceId, MatterBridgeIntegrationHost.RunningLink link, InfrastructureDeviceEventFeed holderEvents,
        InfrastructureDeviceEventFeed otherEvents, InfrastructureTypedDeviceStateFeed otherStates, Channel<MatterBridgeStateMessage> sent,
        Channel<Guid> published) : IAsyncDisposable
    {
        private readonly List<MatterBridgeStateMessage> frames = [];

        public Guid DeviceId => deviceId;
        public InfrastructureDeviceEventFeed HolderEvents => holderEvents;
        public InfrastructureDeviceEventFeed OtherEvents => otherEvents;

        public Task ReportElsewhereAsync(
            IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state, long version, DateTimeOffset captured,
            Guid? reported = null) =>
            otherStates.PublishAsync(Snapshot(reported ?? deviceId, captured), state,
                new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(reported ?? deviceId, version, []), CancellationToken.None);

        public Task<Guid> PublishedDeviceAsync() => published.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public async Task<IReadOnlyList<MatterBridgeStateMessage>> FramesAsync(int count)
        {
            while (frames.Count < count)
            {
                frames.Add(await sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            }

            return frames;
        }

        public ValueTask DisposeAsync() => link.DisposeAsync();
    }

    private async Task<World> NewWorldAsync(string deviceType)
    {
        var deviceId = Guid.NewGuid();
        var holderEvents = NewEventFeed();
        var link = BuildLink(deviceId, deviceType, buses.Add(), holderEvents);
        var sent = Channel.CreateUnbounded<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State && payload is MatterBridgeStateMessage message) sent.Writer.TryWrite(message);
        });
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);
        await link.StartAsync(CancellationToken.None);
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var bridge = Guid.NewGuid();
        var workloads = Substitute.For<IApplicationWorkloadLocator>();
        workloads.Known(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId).Returns(bridge);
        var sessions = Substitute.For<IWorkloadSessionRegistry>();
        sessions.LocateAsync(bridge, Arg.Any<CancellationToken>()).Returns(new AdapterSessionLocation.At("holder"));
        var otherStates = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var otherEvents = NewEventFeed();
        var published = Channel.CreateUnbounded<Guid>();
        var observer = buses.Add();
        observer.Subscribe<MatterBridgeLiveState>(
            ClusterChannels.MatterBridgeLiveState, (message, _) => published.Writer.WriteAsync(message.LogicalDeviceId).AsTask());
        observer.Subscribe<MatterBridgeButtonPress>(
            ClusterChannels.MatterBridgeButtonPress, (message, _) => published.Writer.WriteAsync(message.LogicalDeviceId).AsTask());
        var publisher = new MatterBridgeRemotePublisher(
            otherStates, otherEvents, sessions, workloads, ViewOf(ExposureOf(deviceId)), buses.Add(),
            new ReplicaProcessIdentity(new StubReplicaIdentity("other")), TestDomainMetrics.Create());
        await publisher.StartAsync(CancellationToken.None);
        return new World(deviceId, link, holderEvents, otherEvents, otherStates, sent, published);
    }

    private static DeviceEventSnapshot PressOf(Guid id, int button, DateTimeOffset? observedAt = null) => new(
        id, DeviceEventTypeTokens.ButtonSingleClick, new DeviceEventPayload(ButtonIndex: button), DateTimeOffset.UtcNow, null, observedAt);

    private static InfrastructureDeviceEventFeed NewEventFeed() =>
        new(NullLogger<InfrastructureDeviceEventFeed>.Instance);

    private static MatterBridgeIntegrationHost.RunningLink BuildLink(
        Guid deviceId, string deviceType, IClusterBus bus, InfrastructureDeviceEventFeed events)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var read = Substitute.For<IDeviceReadAccess>();
        var devices = Substitute.For<IMatterBridgeDeviceReader>();
        devices.ReadVisibleAsync(BridgeIdentity, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, MatterBridgeDeviceContent> { [deviceId] = new("Online", null, null) });
        var options = new MatterBridgeOptions(true, "integration", BridgeIdentity);
        var views = new MatterBridgeConfigViews(
            ViewOf(ExposureOf(deviceId)),
            ViewOf(DeviceState.Load([new DeviceRow(deviceId, "lamp", deviceType, null, [])])),
            ViewOf(AccessState.Build(new AccessRows([], [], [], [], []))),
            ViewOf(new PluginConfig(1, null!, null!, null!, PluginGrantState.Build([], null), null!)));
        return new MatterBridgeIntegrationHost.RunningLink(
            options, new TestHostServices(read, Substitute.For<ISceneControlAccess>()),
            Substitute.For<IServiceScopeFactory>(), clock, null!, events,
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance), bus,
            devices, views, TestDomainMetrics.Create(), _ => Task.CompletedTask,
            new RecordingSession(), NullLogger<MatterBridgeIntegrationHost.RunningLink>.Instance);
    }

    private static MatterBridgeState ExposureOf(Guid deviceId) => new(
        new MatterBridgeOptions(true, "integration", BridgeIdentity),
        new[] { deviceId }.ToFrozenDictionary(id => id, _ => new MatterDeviceExposure(null, null, null)),
        FrozenDictionary<Guid, MatterSceneExposure>.Empty);

    private static IConfigView<TState> ViewOf<TState>(TState state)
        where TState : class
    {
        var view = Substitute.For<IConfigView<TState>>();
        view.TryGet().Returns(state);
        return view;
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
