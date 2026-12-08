using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Integrations;
using Reeve.Cluster;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts;
using Reeve.Contracts.Serialization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Spin = Reeve.Infrastructure.Tests.Plugins.Spin;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Devices;
using Reeve.Tests.Shared;
using Xunit;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeCrossReplicaTests
{
    [Fact]
    public async Task A_state_report_ingested_on_the_non_owner_reaches_the_link_owner_relay()
    {
        var broker = new FakeClusterBroker();
        using var owner = new MatterBridgeLiveStateRelay(broker.BusFor("owner"), NullLogger<MatterBridgeLiveStateRelay>.Instance);
        using var ingest = new MatterBridgeLiveStateRelay(broker.BusFor("ingest"), NullLogger<MatterBridgeLiveStateRelay>.Instance);
        MatterBridgeLiveState? received = null;
        using var subscription = owner.Subscribe((state, _) => { received = state; return Task.CompletedTask; });
        var state = new MatterBridgeLiveState(Guid.NewGuid(), Guid.NewGuid(), 1, true, DateTimeOffset.UtcNow,
            new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true),
            });

        await BoundedAsync(ingest.TryPublishAsync(state));

        received.Should().BeEquivalentTo(state);
    }

    [Fact]
    public async Task Forwarder_delivers_to_owner_session_and_reconcile_heals_a_report_dropped_during_bus_outage()
    {
        var broker = new FakeClusterBroker();
        var ownerProcess = new ReplicaProcess("owner", Guid.NewGuid());
        var deviceId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        var ownerFeed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        using var ownerRelay = new MatterBridgeLiveStateRelay(broker.BusFor("owner"), NullLogger<MatterBridgeLiveStateRelay>.Instance);
        var reader = new MutableLiveStateReader();
        await using var ownerLink = BuildLink(readAccess: ExposedRead(deviceId, out _), channel: new RecordingSession(),
            liveStateRelay: ownerRelay, liveStateReader: reader, typedFeed: ownerFeed);
        var frames = new ConcurrentQueue<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ownerLink.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State && payload is MatterBridgeStateMessage message) frames.Enqueue(message);
        });
        await BoundedAsync(ownerLink.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(ownerLink.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => reader.ReadCount > 0);

        var ingestFeed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        using var ingestRelay = new MatterBridgeLiveStateRelay(broker.BusFor("ingest"), NullLogger<MatterBridgeLiveStateRelay>.Instance);
        var linkClient = Substitute.For<IMatterBridgeLinkClient>();
        linkClient.FindHolderAsync(Arg.Any<CancellationToken>())
            .Returns(new MatterBridgeLinkHolder(MatterBridgeHolderKind.Elsewhere, ownerProcess.ReplicaId));
        var ingestRead = ExposedRead(deviceId, out var ingestReadCount);
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IPluginHostServices>(new MinimalHostServices(
                ingestRead, Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>())));
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        await using var forwarder = new MatterBridgeLiveStateForwarder(ingestFeed,
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance), ingestRelay,
            new LocalMatterBridgeButtonPressRelay(), IngestIdentity, new PressMetricsProbe().Metrics,
            Substitute.For<IMatterBridgeLinkGate>(), Substitute.For<IMatterBridgeIntegrationHost>(), linkClient,
            new DerivedMatterGenerations(
                Guid.NewGuid(), new MatterBridgeOptions(Enabled: true, BridgeIdentityId: BridgeIdentityId), ingestRead,
                Substitute.For<ISceneControlAccess>(), () => new HashSet<Guid>()),
            MatterGenerationRig.Scopes(), new MatterBridgeStateSignal(),
            factory, resolver, TimeProvider.System, NullLogger<MatterBridgeLiveStateForwarder>.Instance);
        await BoundedAsync(forwarder.StartAsync(CancellationToken.None));
        await WaitUntilAsync(() => ingestReadCount() >= 2);
        await SettleAsync(forwarder);

        var frame = new MatterBridgeLiveState(deviceId, sourceId, 4, true, DateTimeOffset.UnixEpoch,
            new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true) });
        reader.Probes[deviceId] = new MatterBridgeLiveStateProbe(sourceId, 4, true);
        reader.States[deviceId] = frame;
        await BoundedAsync(ingestFeed.PublishAsync(Snapshot(deviceId, DateTimeOffset.UtcNow), State(true),
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(sourceId, 4), CancellationToken.None));
        await WaitUntilAsync(() => frames.Count == 1);
        frames.TryPeek(out var delivered);
        delivered!.CanonicalState["light.isOn"]!.Toggle.Should().BeTrue();

        broker.DropLiveStateFrames = true;
        var lost = frame with { StateVersion = 5, CapturedAtUtc = DateTimeOffset.UtcNow.AddSeconds(1), CanonicalState = State(false) };
        reader.Probes[deviceId] = new MatterBridgeLiveStateProbe(sourceId, 5, true);
        reader.States[deviceId] = lost;
        await BoundedAsync(ingestFeed.PublishAsync(Snapshot(deviceId, lost.CapturedAtUtc), State(false),
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(sourceId, 5), CancellationToken.None));
        await SettleAsync(forwarder);
        frames.Should().ContainSingle("the broker drops the live-state relay while unavailable");
        broker.DropLiveStateFrames = false;
        await BoundedAsync(broker.ReconcileAsync("owner", ClusterChannels.MatterBridgeLiveState));
        await WaitUntilAsync(() => frames.Count == 2);
        frames.Last().CanonicalState["light.isOn"]!.Toggle.Should().BeFalse();

        await BoundedAsync(forwarder.StopAsync(CancellationToken.None));
    }


    private sealed class PressWorld : IAsyncDisposable
    {
        public required Guid DeviceId { get; init; }
        public required InfrastructureDeviceEventFeed OwnerEvents { get; init; }
        public required InfrastructureDeviceEventFeed IngestEvents { get; init; }
        public required MatterBridgeIntegrationHost.RunningLink OwnerLink { get; init; }
        public required MatterBridgeLiveStateForwarder Forwarder { get; init; }
        public required FakeClusterBroker Broker { get; init; }
        public required ConcurrentQueue<MatterBridgeStateMessage> Frames { get; init; }
        public required PressMetricsProbe IngestMetrics { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Forwarder.DisposeAsync();
            await OwnerLink.DisposeAsync();
        }
    }

    private static async Task<PressWorld> NewPressWorldAsync()
    {
        var broker = new FakeClusterBroker();
        var deviceId = Guid.NewGuid();
        var ownerEvents = new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);
        var ownerLink = BuildLink(readAccess: ExposedRead(deviceId, out _, DeviceType.SceneController), channel: new RecordingSession(),
            pressRelay: new MatterBridgeButtonPressRelay(broker.BusFor("owner"), NullLogger<MatterBridgeButtonPressRelay>.Instance),
            clustered: true, eventFeed: ownerEvents);
        var frames = new ConcurrentQueue<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ownerLink.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State && payload is MatterBridgeStateMessage message) frames.Enqueue(message);
        });
        await BoundedAsync(ownerLink.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(ownerLink.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var ingestEvents = new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);
        var linkClient = Substitute.For<IMatterBridgeLinkClient>();
        linkClient.FindHolderAsync(Arg.Any<CancellationToken>()).Returns(new MatterBridgeLinkHolder(MatterBridgeHolderKind.Elsewhere, "owner"));
        var ingestRead = ExposedRead(deviceId, out var ingestReadCount, DeviceType.SceneController);
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IPluginHostServices>(new MinimalHostServices(
                ingestRead, Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>())));
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        var ingestMetrics = new PressMetricsProbe();
        var forwarder = new MatterBridgeLiveStateForwarder(
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance), ingestEvents,
            new LocalMatterBridgeLiveStateRelay(), new MatterBridgeButtonPressRelay(broker.BusFor("ingest"), NullLogger<MatterBridgeButtonPressRelay>.Instance),
            IngestIdentity, ingestMetrics.Metrics,
            Substitute.For<IMatterBridgeLinkGate>(), Substitute.For<IMatterBridgeIntegrationHost>(), linkClient,
            new DerivedMatterGenerations(
                Guid.NewGuid(), new MatterBridgeOptions(Enabled: true, BridgeIdentityId: BridgeIdentityId), ingestRead,
                Substitute.For<ISceneControlAccess>(), () => new HashSet<Guid>()),
            MatterGenerationRig.Scopes(), new MatterBridgeStateSignal(),
            factory, resolver, TimeProvider.System, NullLogger<MatterBridgeLiveStateForwarder>.Instance);
        await BoundedAsync(forwarder.StartAsync(CancellationToken.None));
        await WaitUntilAsync(() => ingestReadCount() >= 2);
        await SettleAsync(forwarder);
        return new PressWorld
        {
            DeviceId = deviceId, OwnerEvents = ownerEvents, IngestEvents = ingestEvents, OwnerLink = ownerLink,
            Forwarder = forwarder, Broker = broker, Frames = frames, IngestMetrics = ingestMetrics,
        };
    }

    private static DeviceEventSnapshot PressOf(Guid id, int button, DateTimeOffset? observedAt = null) => new(
        id, DeviceEventTypeTokens.ButtonSingleClick, new DeviceEventPayload(ButtonIndex: button), DateTimeOffset.UtcNow, null, observedAt);

    [Fact]
    public async Task Disposing_a_started_link_releases_its_press_subscription()
    {
        var broker = new FakeClusterBroker();
        var link = BuildLink(pressRelay: new MatterBridgeButtonPressRelay(broker.BusFor("owner"), NullLogger<MatterBridgeButtonPressRelay>.Instance),
            clustered: true);
        var peer = new MatterBridgeButtonPressRelay(broker.BusFor("peer"), NullLogger<MatterBridgeButtonPressRelay>.Instance);
        var press = new MatterBridgeButtonPress(Guid.NewGuid(), 1, DateTimeOffset.UnixEpoch, "event:key", Guid.NewGuid());
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        (await peer.TryPublishAsync(press)).Should().BeTrue("a started link holds the subscription");

        await link.DisposeAsync();

        broker.SubscriptionCount.Should().Be(0);
        (await peer.TryPublishAsync(press)).Should().BeFalse();
    }

    [Fact]
    public async Task A_press_ingested_on_the_non_owner_reaches_the_owner_session_exactly_once()
    {
        await using var world = await NewPressWorldAsync();

        await BoundedAsync(world.IngestEvents.PublishAsync(PressOf(world.DeviceId, 3, DateTimeOffset.UtcNow), CancellationToken.None));
        await WaitUntilAsync(() => world.Frames.Count == 1);
        await SettlePressesAsync(world.Forwarder);

        world.Frames.Should().ContainSingle().Which.CanonicalState["scenecontroller.button"]!.Number.Should().Be(3);
        world.IngestMetrics.Count("forwarded").Should().Be(1);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task One_press_ingested_on_both_replicas_reaches_the_bridge_once_in_either_order(bool ownerFirst, bool occurrenceNamed)
    {
        await using var world = await NewPressWorldAsync();
        var press = PressOf(world.DeviceId, 4, occurrenceNamed ? DateTimeOffset.UtcNow : null);

        if (ownerFirst)
        {
            await BoundedAsync(world.OwnerEvents.PublishAsync(press, CancellationToken.None));
            await WaitUntilAsync(() => world.Frames.Count == 1);
            await BoundedAsync(world.IngestEvents.PublishAsync(press, CancellationToken.None));
            await WaitUntilAsync(() => world.IngestMetrics.Count("forwarded") == 1);
        }
        else
        {
            await BoundedAsync(world.IngestEvents.PublishAsync(press, CancellationToken.None));
            await WaitUntilAsync(() => world.Frames.Count == 1);
            await BoundedAsync(world.OwnerEvents.PublishAsync(press, CancellationToken.None));
        }
        await SettlePressesAsync(world.Forwarder);

        world.Frames.Should().ContainSingle();
    }

    [Fact]
    public async Task Two_identical_payload_named_presses_ingested_on_both_replicas_reach_the_bridge_twice()
    {
        await using var world = await NewPressWorldAsync();
        var press = PressOf(world.DeviceId, 4);

        for (var round = 1; round <= 2; round++)
        {
            await BoundedAsync(world.OwnerEvents.PublishAsync(press, CancellationToken.None));
            await BoundedAsync(world.IngestEvents.PublishAsync(press, CancellationToken.None));
            await WaitUntilAsync(() => world.IngestMetrics.Count("forwarded") == round);
            await SettlePressesAsync(world.Forwarder);
        }

        world.Frames.Should().HaveCount(2);
    }

    private static readonly Guid BridgeIdentityId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static ReplicaProcessIdentity IngestIdentity
    {
        get
        {
            var identity = Substitute.For<IReplicaIdentity>();
            identity.ReplicaId.Returns("ingest");
            return new ReplicaProcessIdentity(identity);
        }
    }

    [Fact]
    public async Task The_owner_reconciles_changed_config_on_its_tick()
    {
        var time = new FakeTimeProvider();
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId));
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(true);
        await using var host = NewConvergenceHost(settings, probe, gate, time);
        await host.StartAsync(CancellationToken.None);
        await gate.Enter!(CancellationToken.None);
        await probe.WaitForStartsAsync(1);

        settings.Options = settings.Options with { InstanceId = "changed" };
        var observed = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await observed.WaitAsync(TimeSpan.FromSeconds(5));
        await probe.WaitForStopsAsync(1);
        await probe.WaitForStartsAsync(2);
    }

    [Fact]
    public async Task The_owner_starts_stops_and_does_not_reload_unchanged_config()
    {
        var time = new SignallingClock();
        var settings = new MutableMatterSettings(new MatterBridgeOptions());
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(true);
        await using var host = NewConvergenceHost(settings, probe, gate, time);
        await host.StartAsync(CancellationToken.None);

        settings.Options = new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId);
        var enabledRead = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await enabledRead.WaitAsync(TimeSpan.FromSeconds(5));
        await probe.WaitForStartsAsync(1);
        await WaitUntilAsync(() => host.LinkForTest is not null);
        await time.TimerWithDue(host.LinkForTest!.PeriodicRebuildInterval);

        var unchangedRead = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await unchangedRead.WaitAsync(TimeSpan.FromSeconds(5));

        settings.Options = settings.Options with { Enabled = false };
        var disabledRead = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await disabledRead.WaitAsync(TimeSpan.FromSeconds(5));
        await probe.WaitForStopsAsync(1);
        probe.Starts.Should().Be(1);
    }

    [Fact]
    public async Task A_non_owner_tick_is_processed_and_a_later_owner_tick_reads_config_once()
    {
        var time = new FakeTimeProvider();
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId));
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(false);
        await using var host = NewConvergenceHost(settings, probe, gate, time);
        await host.StartAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(30));
        await gate.WaitForOwnerChecksAsync(1);

        settings.Reads.Should().Be(0);
        gate.IsOwner = true;
        var ownerRead = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await ownerRead.WaitAsync(TimeSpan.FromSeconds(5));
        await probe.WaitForStartsAsync(1);
        settings.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_options_read_is_retried_on_a_later_tick()
    {
        var time = new FakeTimeProvider();
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId))
        {
            FailNextRead = true,
        };
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(true);
        await using var host = NewConvergenceHost(settings, probe, gate, time);
        await host.StartAsync(CancellationToken.None);

        var failedRead = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await failedRead.WaitAsync(TimeSpan.FromSeconds(5));
        probe.Starts.Should().Be(0);

        var retriedRead = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await retriedRead.WaitAsync(TimeSpan.FromSeconds(5));
        await probe.WaitForStartsAsync(1);
        settings.Reads.Should().Be(2);
    }

    [Fact]
    public async Task An_identity_change_reloads_the_running_link_without_a_hint()
    {
        var time = new FakeTimeProvider();
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId));
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(true);
        await using var host = NewConvergenceHost(settings, probe, gate, time);
        await host.StartAsync(CancellationToken.None);
        await gate.Enter!(CancellationToken.None);
        await probe.WaitForStartsAsync(1);

        settings.Options = settings.Options with { BridgeIdentityId = Guid.NewGuid() };
        var changedRead = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await changedRead.WaitAsync(TimeSpan.FromSeconds(5));
        await probe.WaitForStopsAsync(1);
        await probe.WaitForStartsAsync(2);
    }

    [Fact]
    public async Task Ownership_loss_during_the_options_read_cannot_leave_a_running_link()
    {
        var time = new SignallingClock();
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId));
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(true);
        await using var host = NewConvergenceHost(settings, probe, gate, time);
        await host.StartAsync(CancellationToken.None);
        await gate.Enter!(CancellationToken.None);
        await probe.WaitForStartsAsync(1);
        await time.TimerWithDue(host.LinkForTest!.PeriodicRebuildInterval);

        settings.OnRead = readNumber =>
        {
            if (readNumber == 2)
            {
                gate.IsOwner = false;
                gate.Exit!(CancellationToken.None).GetAwaiter().GetResult();
            }
        };
        var reconcilingRead = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await reconcilingRead.WaitAsync(TimeSpan.FromSeconds(5));
        await probe.WaitForStopsAsync(1);

        time.Advance(TimeSpan.FromSeconds(30));
        await gate.WaitForOwnerChecksAsync(4);
        time.Advance(TimeSpan.FromSeconds(30));
        await gate.WaitForOwnerChecksAsync(5);

        probe.Starts.Should().Be(1);
        settings.Reads.Should().Be(2);
    }

    [Fact]
    public async Task Ownership_loss_before_the_in_gate_check_cannot_start_a_link_after_a_tick()
    {
        var time = new FakeTimeProvider();
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId));
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(true) { OwnerScript = check => check <= 2 };
        await using var host = NewConvergenceHost(settings, probe, gate, time);
        await host.StartAsync(CancellationToken.None);

        time.Advance(TimeSpan.FromSeconds(30));
        await gate.WaitForOwnerChecksAsync(2);
        time.Advance(TimeSpan.FromSeconds(30));
        await gate.WaitForOwnerChecksAsync(3);

        probe.Starts.Should().Be(0);
        settings.Reads.Should().Be(1);
    }

    [Fact]
    public async Task Gate_enter_after_stop_does_not_start_a_link()
    {
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId));
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(true);
        await using var host = NewConvergenceHost(settings, probe, gate, new FakeTimeProvider());
        await host.StartAsync(CancellationToken.None);

        await host.StopAsync(CancellationToken.None);
        await gate.Enter!(CancellationToken.None);

        probe.Starts.Should().Be(0);
    }

    [Fact]
    public async Task A_state_signal_wakes_the_config_pass_which_reloads_on_changed_options()
    {
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId));
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(true);
        var signal = new MatterBridgeStateSignal();
        await using var host = NewConvergenceHost(settings, probe, gate, new FakeTimeProvider(), signal);
        await host.StartAsync(CancellationToken.None);
        await gate.Enter!(CancellationToken.None);
        await probe.WaitForStartsAsync(1);

        settings.Options = settings.Options with { InstanceId = "changed" };
        signal.Raise();

        await probe.WaitForStopsAsync(1);
        await probe.WaitForStartsAsync(2);
    }

    [Fact]
    public async Task A_narrowed_grant_reloads_the_link_and_the_new_gate_drops_the_ungranted_type()
    {
        var light = LightSummary(DeviceType.Light);
        var plug = LightSummary(DeviceType.Outlet);
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId))
        {
            Grants = MatterGenerationRig.GrantedTypes("Light", "Outlet"),
            Devices = [light, plug],
        };
        var builtOn = new ConcurrentQueue<IGeneration?>();
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var context = call.Arg<PluginHostServicesContext>();
            builtOn.Enqueue(context.BuiltOn);
            var stored = context.BuiltOn!.Get<PluginGrantState>(PluginGrantConvergence.AggregateType)
                .Lookup(context.RepositoryId, context.PluginTypeId);
            var scope = PluginEffectiveGrant.Resolve(context.RepositoryId, context.Requested, stored).DeviceTypes;
            var read = Substitute.For<IDeviceReadAccess>();
            read.TypedStateFeed.Returns(new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance));
            read.GetVisibleDevicesForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
                Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
                    [.. new[] { light, plug }.Where(device => scope.Admits(device.DeviceType))]));
            var services = Substitute.For<IPluginHostServices, IAsyncDisposable>();
            services.TryGet<IDeviceReadAccess>().Returns(read);
            services.TryGet<IDeviceControlAccess>().Returns(Substitute.For<IDeviceControlAccess>());
            services.TryGet<ISceneControlAccess>().Returns(Substitute.For<ISceneControlAccess>());
            return Task.FromResult(services);
        });
        var probe = new LinkStartProbe(factory);
        var gate = new MutableLinkGate(true);
        var signal = new MatterBridgeStateSignal();
        await using var host = NewConvergenceHost(settings, probe, gate, new FakeTimeProvider(), signal);
        await host.StartAsync(CancellationToken.None);
        await gate.Enter!(CancellationToken.None);
        await probe.WaitForStartsAsync(1);
        await WaitUntilAsync(() => host.LinkForTest?.ExposedVisibleDevicesForTest.Count == 2);
        builtOn.Should().ContainSingle().Which.Should().NotBeNull("the facade is built from the pin the options came from");

        settings.Grants = MatterGenerationRig.GrantedTypes("Light");
        signal.Raise();

        await probe.WaitForStopsAsync(1);
        await probe.WaitForStartsAsync(2);
        await WaitUntilAsync(() => host.LinkForTest?.ExposedVisibleDevicesForTest.Count == 1);
        host.LinkForTest!.ExposedVisibleDevicesForTest.Keys.Should().BeEquivalentTo([light.Id]);
        builtOn.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_failed_link_start_is_retried_on_the_tick_and_not_on_every_state_signal()
    {
        var time = new FakeTimeProvider();
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId));
        var attempts = 0;
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns<Task<IPluginHostServices>>(_ =>
        {
            Interlocked.Increment(ref attempts);
            throw new InvalidOperationException("start failed");
        });
        var gate = new MutableLinkGate(true);
        var signal = new MatterBridgeStateSignal();
        await using var host = NewConvergenceHost(settings, new LinkStartProbe(), gate, time, signal, factory);
        await host.StartAsync(CancellationToken.None);
        await gate.Enter!(CancellationToken.None);
        attempts.Should().Be(1);

        var first = settings.ExpectRead();
        signal.Raise();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        var second = settings.ExpectRead();
        signal.Raise();
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        attempts.Should().Be(1, "a generation of an input does not retry a start that just failed");

        time.Advance(TimeSpan.FromSeconds(30));
        await WaitUntilAsync(() => Volatile.Read(ref attempts) == 2);
    }

    private static TypedDeviceSummaryResponse LightSummary(DeviceType type) => new(
        Id: Guid.NewGuid(), SourceId: "src:" + Guid.NewGuid().ToString("N"), FriendlyName: type.ToString(), DeviceType: type.ToString(),
        Availability: "Online", RoomId: null, RoomName: null, CategoryId: null, CategoryKey: null, CategoryName: null,
        CapturedAtUtc: DateTimeOffset.UnixEpoch, LastSeenAtUtc: DateTimeOffset.UnixEpoch, Freshness: "Fresh", IsControllable: true,
        EffectiveAccess: new EffectiveDeviceAccessResponse(Guid.Empty, true, true, "Role", null, false, true),
        UnmappedProperties: [], Capabilities: null, AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(type, []), CanonicalState: null);

    [Fact]
    public async Task A_non_owner_ignores_state_signals()
    {
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId));
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(false);
        var signal = new MatterBridgeStateSignal();
        await using var host = NewConvergenceHost(settings, probe, gate, new FakeTimeProvider(), signal);
        await host.StartAsync(CancellationToken.None);

        signal.Raise();
        await gate.WaitForOwnerChecksAsync(1);

        settings.Reads.Should().Be(0);
        probe.Starts.Should().Be(0);
    }

    [Fact]
    public async Task The_config_pass_reads_options_from_one_pin_and_skips_when_not_serving()
    {
        var time = new FakeTimeProvider();
        var settings = new MutableMatterSettings(new MatterBridgeOptions(true, BridgeIdentityId: BridgeIdentityId)) { Serving = false };
        var probe = new LinkStartProbe();
        var gate = new MutableLinkGate(true);
        await using var host = NewConvergenceHost(settings, probe, gate, time);
        await host.StartAsync(CancellationToken.None);

        var notServing = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await notServing.WaitAsync(TimeSpan.FromSeconds(5));
        probe.Starts.Should().Be(0);

        settings.Serving = true;
        var serving = settings.ExpectRead();
        time.Advance(TimeSpan.FromSeconds(30));
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
        await probe.WaitForStartsAsync(1);
        settings.Reads.Should().Be(2, "one pin per pass, however many decisions the pass makes");
    }

    private static MatterBridgeIntegrationHost NewConvergenceHost(
        MutableMatterSettings settings,
        LinkStartProbe probe,
        MutableLinkGate gate,
        TimeProvider timeProvider,
        MatterBridgeStateSignal? signal = null,
        IPluginHostServicesFactory? hostServicesFactory = null)
    {
        settings.CountReadsOfThisFlow();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(clock));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(scope);

        var factory = hostServicesFactory ?? probe;

        var host = new MatterBridgeIntegrationHost(
            scopes,
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            Substitute.For<IPluginDeviceOwnershipIndex>(), NullLoggerFactory.Instance, factory,
            Substitute.For<IPluginSystemUserResolver>(), clock, gate,
            Substitute.For<IMatterBridgeSessionChannel>(),
            Substitute.For<IMatterBridgeInboundFrameRelay>(), new LocalMatterBridgeLiveStateRelay(), new LocalMatterBridgeButtonPressRelay(),
            Substitute.For<IMatterBridgeLiveStateReader>(), Substitute.For<Reeve.Infrastructure.Cluster.IOwnershipCoordinationMode>(),
            Substitute.For<Reeve.Application.Devices.IDeviceAccessChangeSource>(),
            settings, MatterGenerationRig.Scopes(), signal ?? new MatterBridgeStateSignal(), new PressMetricsProbe().Metrics,
            NullLogger<MatterBridgeIntegrationHost>.Instance, timeProvider: timeProvider,
            configReconcileInterval: TimeSpan.FromSeconds(30));
        return host;
    }

    private sealed class MutableMatterSettings : IClusterGenerations
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource> reads = new();
        private readonly AsyncLocal<bool> hostFlow = new();
        private readonly FakeGenerationStore store = new();
        private MatterBridgeOptions options;
        private int readsCount;
        private PluginGrantState grants = MatterGenerationRig.NoGrants();
        private IReadOnlyList<TypedDeviceSummaryResponse> devices = [];

        public MutableMatterSettings(MatterBridgeOptions initial)
        {
            options = initial;
            Publish();
        }

        public IReadOnlyList<TypedDeviceSummaryResponse> Devices
        {
            get => devices;
            set
            {
                devices = value;
                Publish();
            }
        }

        public PluginGrantState Grants
        {
            get => grants;
            set
            {
                grants = value;
                Publish();
            }
        }

        public MatterBridgeOptions Options
        {
            get => options;
            set
            {
                options = value;
                Publish();
            }
        }

        public int Reads => Volatile.Read(ref readsCount);
        public bool FailNextRead { get; set; }
        public bool Serving { get; set; } = true;
        public Action<int>? OnRead { get; set; }
        public IGeneration? Current => store.Current;

        public Task ExpectRead()
        {
            var target = Reads + 1;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reads[target] = signal;
            return signal.Task;
        }

        public void CountReadsOfThisFlow() => hostFlow.Value = true;

        public IGeneration? TryPin()
        {
            if (!hostFlow.Value)
                return store.TryPin();
            var count = Interlocked.Increment(ref readsCount);
            if (reads.TryRemove(count, out var signal)) signal.TrySetResult();
            if (FailNextRead)
            {
                FailNextRead = false;
                throw new InvalidOperationException("temporary state read failure");
            }
            OnRead?.Invoke(count);
            return Serving ? store.TryPin() : null;
        }

        private void Publish() => store.Publish(MatterGenerationRig.States(
            MatterGenerationRig.BridgeState(options, devices.Select(device => device.Id)),
            MatterGenerationRig.DeviceStateOf([.. devices]), grants));
    }

    private sealed class MutableLinkGate(bool owner) : IMatterBridgeLinkGate
    {
        private int ownerChecks;
        private readonly ConcurrentDictionary<int, TaskCompletionSource> ownerCheckSignals = new();
        private bool isOwner = owner;
        public Func<int, bool>? OwnerScript { get; set; }
        public Func<CancellationToken, Task>? Enter { get; set; }
        public Func<CancellationToken, Task>? Exit { get; set; }
        public bool IsOwner
        {
            get
            {
                var checks = Interlocked.Increment(ref ownerChecks);
                var answer = OwnerScript?.Invoke(checks) ?? Volatile.Read(ref isOwner);
                if (ownerCheckSignals.TryRemove(checks, out var signal)) signal.TrySetResult();
                return answer;
            }
            set => Volatile.Write(ref isOwner, value);
        }
        public void EnsureOwner()
        {
        }
        public void Bind(Func<CancellationToken, Task> onEnter, Func<CancellationToken, Task> onExit)
        {
            Enter = onEnter;
            Exit = onExit;
        }
        public Task WaitForOwnerChecksAsync(int count)
        {
            var signal = ownerCheckSignals.GetOrAdd(count, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
            if (Volatile.Read(ref ownerChecks) >= count) signal.TrySetResult();
            return signal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class SignallingClock : FakeTimeProvider
    {
        private readonly ConcurrentDictionary<TimeSpan, TaskCompletionSource> armed = new();

        public Task TimerWithDue(TimeSpan due) => Armed(due).Task.WaitAsync(TimeSpan.FromSeconds(5));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Armed(dueTime).TrySetResult();
            return timer;
        }

        private TaskCompletionSource Armed(TimeSpan due) =>
            armed.GetOrAdd(due, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private sealed class LinkStartProbe(IPluginHostServicesFactory? inner = null) : IPluginHostServicesFactory
    {
        private int starts;
        private int stops;
        private readonly ConcurrentDictionary<int, TaskCompletionSource> started = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> stopped = new();

        public int Starts => Volatile.Read(ref starts);

        public async Task<IPluginHostServices> CreateAsync(PluginHostServicesContext context, CancellationToken cancellationToken)
        {
            var services = inner is null ? Standard() : await inner.CreateAsync(context, cancellationToken);
            if (services is IAsyncDisposable disposable)
            {
                disposable.DisposeAsync().Returns(_ =>
                {
                    var count = Interlocked.Increment(ref stops);
                    stopped.GetOrAdd(count, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                    return ValueTask.CompletedTask;
                });
            }

            var number = Interlocked.Increment(ref starts);
            started.GetOrAdd(number, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            return services;
        }

        private static IPluginHostServices Standard()
        {
            var read = Substitute.For<IDeviceReadAccess>();
            read.TypedStateFeed.Returns(new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance));
            read.GetVisibleDevicesForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([]));
            var metadata = Substitute.For<IPluginDeviceMetadata>();
            metadata.GetAllAsync(Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(new Dictionary<Guid, JsonDocument?>()));
            read.DeviceMetadata.Returns(metadata);
            var services = Substitute.For<IPluginHostServices, IAsyncDisposable>();
            services.TryGet<IDeviceReadAccess>().Returns(read);
            services.TryGet<IDeviceControlAccess>().Returns(Substitute.For<IDeviceControlAccess>());
            services.TryGet<ISceneControlAccess>().Returns(Substitute.For<ISceneControlAccess>());
            return services;
        }

        public Task WaitForStartsAsync(int count) => started.GetOrAdd(count, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(5));

        public Task WaitForStopsAsync(int count) => stopped.GetOrAdd(count, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task An_inbound_frame_on_a_replica_with_no_link_reaches_the_link_owners_link()
    {
        var broker = new FakeClusterBroker();

        var socketHost = NewHost(broker, "reeve-backend-1", out _);
        var ownerHost = NewHost(broker, "reeve-backend-0", out _);
        var ownerLink = BuildLink();
        ownerHost.AttachLinkForTest(ownerLink);

        await socketHost.StartAsync(CancellationToken.None);
        await ownerHost.StartAsync(CancellationToken.None);

        var state = new MatterBridgeCommissioningState(
            Commissioned: true, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            WindowKind: "enhanced", QrCodePayload: "MT:FROM-THE-SIDECAR", ManualPairingCode: "1234-567-8901");

        await socketHost.IngestDataAsync(MatterBridgeSessionFrames.CreateCommissioningStateData(state));

        ownerLink.LastCommissioningState.Should().NotBeNull();
        ownerLink.LastCommissioningState!.QrCodePayload.Should().Be("MT:FROM-THE-SIDECAR");
        ownerHost.LastCommissioningState!.QrCodePayload.Should().Be("MT:FROM-THE-SIDECAR");
    }

    [Fact]
    public async Task A_matter_originated_canonical_command_on_the_non_owner_still_actuates_the_device()
    {
        var broker = new FakeClusterBroker();
        var socketHost = NewHost(broker, "reeve-backend-1", out _);
        var ownerHost = NewHost(broker, "reeve-backend-0", out _);

        var control = Substitute.For<IDeviceControlAccess>();
        var deviceId = Guid.NewGuid();
        control.SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Reeve.Contracts.DeviceCommandResponse(
                Guid.NewGuid(), deviceId, "light.isOn", "Accepted", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        ownerHost.AttachLinkForTest(BuildLink(control: control));

        await socketHost.StartAsync(CancellationToken.None);
        await ownerHost.StartAsync(CancellationToken.None);

        var command = new MatterBridgeCanonicalCommand(
            "corr-1", deviceId.ToString(), 1, new CanonicalDeviceCommandRequest(DeviceType.Light, []));
        await socketHost.IngestDataAsync(MatterBridgeSessionFrames.CreateCanonicalCommandData(command));

        await control.ReceivedWithAnyArgs(1).SendCanonicalCommandForUserAsync(default, default, default!, default);
    }

    [Fact]
    public async Task A_one_member_host_logs_a_dropped_frame_when_no_peer_received_it()
    {
        var broker = new FakeClusterBroker();
        var log = new CapturingLoggerProvider();
        var host = NewHost(broker, "solo", out _, loggerProvider: log);

        await host.StartAsync(CancellationToken.None);
        await host.IngestDataAsync(MatterBridgeSessionFrames.CreateCommissioningStateData(
            new MatterBridgeCommissioningState(false, false, 0xFFF1, 0x8001)));

        broker.PublishCount.Should().Be(1);
        broker.LastReceiverCount.Should().Be(0);
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("DROPPED")
            && e.Message.Contains(MatterBridgeDataKinds.Commissioning));
    }

    [Fact]
    public async Task A_frame_forwarded_to_a_replica_that_also_has_no_link_is_not_bounced_back_forever()
    {
        var broker = new FakeClusterBroker();
        var log = new CapturingLoggerProvider();
        var a = NewHost(broker, "a", out _, loggerProvider: log);
        var b = NewHost(broker, "b", out _);
        await a.StartAsync(CancellationToken.None);
        await b.StartAsync(CancellationToken.None);

        await a.IngestDataAsync(MatterBridgeSessionFrames.CreateCommissioningStateData(
            new MatterBridgeCommissioningState(false, false, 0xFFF1, 0x8001)));

        broker.PublishCount.Should().Be(1, "the frame is published exactly once and never re-forwarded by the receiver");
        broker.LastReceiverCount.Should().Be(1);
        log.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task An_oversized_frame_is_dropped_with_a_Warning_instead_of_being_published_onto_the_bus()
    {
        var broker = new FakeClusterBroker();
        var log = new CapturingLoggerProvider();
        var relay = new MatterBridgeInboundFrameRelay(
            broker.BusFor("a"), log.CreateLogger<MatterBridgeInboundFrameRelay>());

        var huge = new MatterBridgeFabricList(
            Enumerable.Range(1, 4000)
                .Select(i => new MatterBridgeFabricDescriptor(i, 0x1349, $"node-{i:D12}", $"label-{i:D12}"))
                .ToArray());
        var frame = MatterBridgeSessionFrames.CreateFabricListData(huge);

        var forwarded = await relay.TryForwardAsync(frame);

        forwarded.Should().BeFalse("an over-cap frame must be reported as NOT forwarded so the caller logs the drop");
        broker.PublishCount.Should().Be(0, "nothing over the cap reaches the broker");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("oversized"));
    }

    [Fact]
    public void A_normal_frame_is_nowhere_near_the_forwarding_cap()
    {
        var realistic = new MatterBridgeFabricList(
            Enumerable.Range(1, 16)
                .Select(i => new MatterBridgeFabricDescriptor(i, 0x1349, "1234567890123456789", "Apple Home"))
                .ToArray());
        var frame = MatterBridgeSessionFrames.CreateFabricListData(realistic);
        var bytes = System.Text.Encoding.UTF8.GetByteCount(
            JsonSerializer.Serialize(frame, JsonSerializerOptionsDefaults.CanonicalWire));

        bytes.Should().BeLessThan(MatterBridgeInboundFrameRelay.MaxForwardedFrameBytes / 4);
    }

    [Fact]
    public async Task Resync_from_the_non_owner_makes_the_link_holder_rebuild()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.OwnerLink.RebuildRequestedForTest.Should().BeFalse();

        await world.NonOwnerService.ResyncExposureAsync(Guid.NewGuid());

        world.OwnerLink.RebuildRequestedForTest.Should().BeTrue("the holder of the link ran the resync");
        world.CommissioningRequestsSentDown.Should().BeEmpty("a resync is the host's own rebuild, not a sidecar command");
    }

    [Fact]
    public async Task Resync_with_no_serving_owner_is_busy_and_nothing_rebuilds()
    {
        await using var world = await TwoReplicaWorld.CreateAsync(withOwner: false);

        await FluentActions
            .Awaiting(() => world.NonOwnerService.ResyncExposureAsync(Guid.NewGuid()))
            .Should().ThrowAsync<MatterBridgeLinkBusyException>();
    }

    [Fact]
    public async Task Resync_to_a_holder_that_has_let_the_link_go_is_a_400_not_a_false_success()
    {
        await using var world = await TwoReplicaWorld.CreateAsync(withLink: false);

        await FluentActions
            .Awaiting(() => world.NonOwnerService.ResyncExposureAsync(Guid.NewGuid()))
            .Should().ThrowAsync<IntegrationConfigurationException>()
            .WithMessage("*not connected*");
    }

    [Fact]
    public async Task Resync_on_the_owner_rebuilds_locally_without_an_ask()
    {
        var h = BuildService(isOwner: true);

        await h.Service.ResyncExposureAsync(Guid.NewGuid());

        await h.Host.Received(1).ResyncExposureAsync(Arg.Any<CancellationToken>());
        await h.LinkClient.DidNotReceiveWithAnyArgs().AskAsync(default!, default);
    }

    [Theory]
    [InlineData(AskOutcome.Answered, MatterBridgeLinkResult.NotConnected, typeof(IntegrationConfigurationException))]
    [InlineData(AskOutcome.Answered, MatterBridgeLinkResult.NotOwner, typeof(MatterBridgeLinkBusyException))]
    [InlineData(AskOutcome.Answered, MatterBridgeLinkResult.Unconfirmed, typeof(MatterBridgeCommandUnconfirmedException))]
    [InlineData(AskOutcome.Answered, MatterBridgeLinkResult.Holder, typeof(MatterBridgeCommandUnconfirmedException))]
    [InlineData(AskOutcome.Answered, null, typeof(MatterBridgeCommandUnconfirmedException))]
    [InlineData(AskOutcome.NoOwner, null, typeof(MatterBridgeLinkBusyException))]
    [InlineData(AskOutcome.NotTaken, null, typeof(MatterBridgeLinkBusyException))]
    [InlineData(AskOutcome.TakenUnanswered, null, typeof(MatterBridgeCommandUnconfirmedException))]
    [InlineData(AskOutcome.OwnerLost, null, typeof(MatterBridgeCommandUnconfirmedException))]
    public async Task A_non_owner_maps_each_ask_ending_to_what_the_operator_may_conclude(
        AskOutcome outcome, MatterBridgeLinkResult? result, Type expected)
    {
        var h = BuildService(isOwner: false);
        h.LinkClient.AskAsync(Arg.Any<MatterBridgeCommissioningRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MatterBridgeLinkReply(outcome, result is { } r ? new MatterBridgeLinkAnswer(r) : null));

        var run = () => h.Service.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3);

        (await run.Should().ThrowAsync<Exception>()).Which.Should().BeOfType(expected);
    }

    [Fact]
    public async Task A_non_owner_returns_the_state_the_owner_confirmed()
    {
        var h = BuildService(isOwner: false);
        var fresh = new MatterBridgeCommissioningState(false, true, 0xFFF1, 0x8001, QrCodePayload: "MT:FRESH");
        h.LinkClient.AskAsync(Arg.Is<MatterBridgeCommissioningRequest>(r => r.Action == "open-window"), Arg.Any<CancellationToken>())
            .Returns(new MatterBridgeLinkReply(AskOutcome.Answered, new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Confirmed, fresh)));

        var response = await h.Service.OpenCommissioningWindowAsync(Guid.NewGuid());

        response!.QrCodePayload.Should().Be("MT:FRESH");
    }

    [Fact]
    public async Task Remove_from_the_non_owner_answers_only_once_the_bridge_reports_the_fabric_gone()
    {
        await using var world = await TwoReplicaWorld.CreateAsync(ownerTime: new FakeTimeProvider());

        world.RespondToFabricRemovalWith(index =>
            new MatterBridgeFabricList([new MatterBridgeFabricDescriptor(index, 0x1349, "node-1", "Apple Home")]));

        var removal = world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3);

        await world.CommandsSentDown.NextAsync().WaitAsync(TimeSpan.FromSeconds(5));
        removal.IsCompleted.Should().BeFalse("a list that still holds the fabric confirms nothing");

        await world.PushFabricListAsync(new MatterBridgeFabricList([]));
        await removal.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_silent_sidecar_makes_remove_unconfirmed_and_the_command_did_reach_the_bridge()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.RespondToFabricRemovalWith(_ => null);

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>();

        world.CommissioningRequestsSentDown.Should().ContainSingle(r => r.Action == "remove-fabric" && r.FabricIndex == 3);
    }

    [Fact]
    public async Task A_lost_upward_fabric_list_leaves_the_remove_unconfirmed()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.Broker.DropInboundFrames = true;
        world.RespondToFabricRemovalWith(_ => new MatterBridgeFabricList([]));

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>();
    }

    [Fact]
    public async Task An_owner_that_never_takes_the_request_is_busy_and_nothing_reaches_the_sidecar()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.Ask.Mode = RoutingLinkAsk.AskMode.NotTaken;

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3))
            .Should().ThrowAsync<MatterBridgeLinkBusyException>();

        world.CommissioningRequestsSentDown.Should().BeEmpty("a request the holder never took ran nothing");
        world.ServiceDb.AuditEntries.Should().BeEmpty("nothing ran, so there is no outcome to record");
    }

    [Fact]
    public async Task An_owner_that_takes_the_request_and_goes_silent_leaves_it_unconfirmed()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.Ask.Mode = RoutingLinkAsk.AskMode.TakenUnanswered;

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>();
    }

    [Fact]
    public async Task An_owner_that_dies_after_taking_the_request_leaves_it_unconfirmed()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.Ask.Mode = RoutingLinkAsk.AskMode.OwnerLost;

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>();
    }

    [Fact]
    public async Task A_key_with_no_serving_owner_is_busy_and_nothing_reaches_the_sidecar()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.Ask.Mode = RoutingLinkAsk.AskMode.NoOwner;

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3))
            .Should().ThrowAsync<MatterBridgeLinkBusyException>();

        world.CommissioningRequestsSentDown.Should().BeEmpty();
        world.ServiceDb.AuditEntries.Should().BeEmpty("nothing ran, so there is no outcome to record");
    }

    [Fact]
    public async Task An_owner_whose_handler_throws_is_unconfirmed_not_refused()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.Ask.Mode = RoutingLinkAsk.AskMode.AnsweredWithError;

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>();
    }

    [Fact]
    public async Task An_ask_that_cannot_be_sent_is_busy_and_sends_nothing()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.Ask.Mode = RoutingLinkAsk.AskMode.Throw;

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3))
            .Should().ThrowAsync<MatterBridgeLinkBusyException>();

        world.CommissioningRequestsSentDown.Should().BeEmpty();
        world.ServiceDb.AuditEntries.Should().BeEmpty("nothing ran, so there is no outcome to record");
    }

    [Fact]
    public async Task A_sidecar_that_keeps_the_index_in_its_list_never_confirms_the_remove()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.RespondToFabricRemovalWith(index =>
            new MatterBridgeFabricList([new MatterBridgeFabricDescriptor(index, 0x1349, "node-1", "Apple Home")]));

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 3))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>(
                "a list that still holds the index confirms nothing");

        world.CommissioningRequestsSentDown.Should().ContainSingle(r => r.FabricIndex == 3);
    }

    [Fact]
    public async Task No_owner_at_all_is_busy_and_never_a_false_success()
    {
        await using var world = await TwoReplicaWorld.CreateAsync(withOwner: false);

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 1))
            .Should().ThrowAsync<MatterBridgeLinkBusyException>();

        world.CommissioningRequestsSentDown.Should().BeEmpty();
        world.ServiceDb.AuditEntries.Should().BeEmpty("nothing ran, so there is no outcome to record");
    }

    [Fact]
    public async Task A_holder_that_has_let_the_link_go_refuses_the_remove_instead_of_guessing()
    {
        await using var world = await TwoReplicaWorld.CreateAsync(withLink: false);

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 1))
            .Should().ThrowAsync<IntegrationConfigurationException>()
            .WithMessage("*not connected*");

        world.CommissioningRequestsSentDown.Should().BeEmpty();
    }

    [Fact]
    public async Task An_owner_whose_sidecar_session_is_down_produces_the_honest_400_not_a_timeout()
    {
        await using var world = await TwoReplicaWorld.CreateAsync(bridgeOnline: false);

        await FluentActions
            .Awaiting(() => world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 1))
            .Should().ThrowAsync<IntegrationConfigurationException>()
            .WithMessage("*not connected*");

        world.CommissioningRequestsSentDown.Should().BeEmpty();
    }

    [Fact]
    public async Task Remove_twice_answers_200_both_times_and_sends_the_command_twice()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.RespondToFabricRemovalWith(_ => new MatterBridgeFabricList([]));

        await world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 5);
        await world.NonOwnerService.RemoveFabricAsync(Guid.NewGuid(), fabricIndex: 5);

        world.CommissioningRequestsSentDown.Should().HaveCount(2);
    }

    [Fact]
    public async Task Open_window_from_the_non_owner_returns_the_owners_real_fresh_code()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();

        var fresh = new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            WindowKind: "enhanced", QrCodePayload: "MT:REAL-FRESH", ManualPairingCode: "9876-543-2100");
        world.RespondToCommissioningRequestWith(_ => fresh);

        var response = await world.NonOwnerService.OpenCommissioningWindowAsync(Guid.NewGuid());

        response.Should().NotBeNull();
        response!.WindowOpen.Should().BeTrue();
        response.QrCodePayload.Should().Be("MT:REAL-FRESH");
        response.ManualPairingCode.Should().Be("9876-543-2100");
    }

    [Fact]
    public async Task Rotate_from_the_non_owner_returns_the_owners_real_rotated_code()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();

        world.OwnerLink.PushCommissioningStateForTest(new MatterBridgeCommissioningState(
            Commissioned: true, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            QrCodePayload: "MT:OLD"));
        world.RespondToCommissioningRequestWith(_ => new MatterBridgeCommissioningState(
            Commissioned: true, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            QrCodePayload: "MT:ROTATED", ManualPairingCode: "1111-222-3333"));

        var response = await world.NonOwnerService.RotatePairingCodeAsync(Guid.NewGuid());

        response!.QrCodePayload.Should().Be("MT:ROTATED");
    }

    [Fact]
    public async Task A_stale_commissioning_projection_is_never_promoted_into_the_open_answer()
    {
        await using var world = await TwoReplicaWorld.CreateAsync();
        world.OwnerLink.PushCommissioningStateForTest(Fossil);
        await world.SeedStaleProjectionAsync(Fossil);

        await FluentActions
            .Awaiting(() => world.NonOwnerService.OpenCommissioningWindowAsync(Guid.NewGuid()))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>(
                "the bridge reported nothing for this request, so the fossil must not be promoted into an answer");
    }

    private static readonly MatterBridgeCommissioningState Fossil = new(
        Commissioned: true, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
        WindowKind: "enhanced", QrCodePayload: "MT:TWENTY-MINUTES-OLD", ManualPairingCode: "0000-000-0000");

    [Fact]
    public async Task The_owner_replica_still_takes_the_direct_in_process_path()
    {
        var h = BuildService(isOwner: true);
        h.Host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>())
            .Returns(new MatterBridgeCommissioningState(false, true, 0xFFF1, 0x8001, QrCodePayload: "MT:LOCAL"));

        var response = await h.Service.OpenCommissioningWindowAsync(Guid.NewGuid());

        response!.QrCodePayload.Should().Be("MT:LOCAL");
        await h.LinkClient.DidNotReceiveWithAnyArgs().AskAsync(default!, default);
    }

    private sealed class TwoReplicaWorld : IAsyncDisposable
    {
        public MatterBridgeIntegrationService NonOwnerService { get; private set; } = null!;
        public MatterBridgeIntegrationHost.RunningLink OwnerLink { get; private set; } = null!;
        public FakeClusterBroker Broker { get; private set; } = null!;
        public RoutingLinkAsk Ask { get; } = new();
        public ReeveDbContext ServiceDb => serviceDb;
        public List<MatterBridgeCommissioningRequest> CommissioningRequestsSentDown { get; } = new();
        public Signal<MatterBridgeCommissioningRequest> CommandsSentDown { get; } = new();

        private MatterBridgeIntegrationHost nonOwnerHost = null!;
        private MatterBridgeIntegrationHost? ownerHost;
        private ServiceProvider ownerProvider = null!;
        private ReeveDbContext serviceDb = null!;
        private IntegrationSettingsStore serviceStore = null!;
        private Func<MatterBridgeCommissioningRequest, MatterBridgeCommissioningState?>? stateResponse;
        private Func<int, MatterBridgeFabricList?>? fabricListResponse;

        public static async Task<TwoReplicaWorld> CreateAsync(
            bool withOwner = true, bool withLink = true, bool bridgeOnline = true, TimeProvider? ownerTime = null)
        {
            var dbName = Guid.NewGuid().ToString();
            var broker = new FakeClusterBroker();
            var world = new TwoReplicaWorld { Broker = broker };

            var serviceDb = NewSharedDb(dbName);
            var serviceStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                serviceDb, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);
            var envelope = MatterBridgeLinkAskKit.Envelope();
            var nonOwnerHost = NewHostWith(
                new MatterBridgeInboundFrameRelay(
                    broker.BusFor("replica-a"), NullLogger<MatterBridgeInboundFrameRelay>.Instance));
            await nonOwnerHost.StartAsync(CancellationToken.None);

            var gate = Substitute.For<IMatterBridgeLinkGate>();
            gate.IsOwner.Returns(false);
            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);

            var service = new MatterBridgeIntegrationService(
                serviceDb,
                serviceStore,
                Substitute.For<IAuthorizationService>(),
                clock,
                nonOwnerHost,
                gate,
                Substitute.For<IDeviceService>(),
                Substitute.For<IDeviceExposureMetadataStore>(),
                MatterBridgeLinkAskKit.Client(world.Ask, envelope, "replica-a"),
                new Reeve.Infrastructure.Tests.Fakes.PassThroughConfigChangeWriter(),
                NullLogger<MatterBridgeIntegrationService>.Instance);

            world.NonOwnerService = service;
            world.nonOwnerHost = nonOwnerHost;
            world.serviceDb = serviceDb;
            world.serviceStore = serviceStore;

            if (!withOwner)
            {
                return world;
            }

            var ownerServices = new ServiceCollection();
        Reeve.Infrastructure.DependencyInjection.ServiceCollectionExtensions.AddDeviceModelGate(ownerServices);
        ownerServices.AddGateAnnouncementFakes();
            ownerServices.AddLogging();
            ownerServices.AddDbContext<ReeveDbContext>(o => o.UseInMemoryDatabase(dbName));
            ownerServices.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            ownerServices.AddScoped<IIntegrationSettingsStore, IntegrationSettingsStore>();
            ownerServices.AddScoped<Reeve.Infrastructure.Cluster.IConfigChangeWriter, Reeve.Infrastructure.Tests.Fakes.PassThroughConfigChangeWriter>();
            ownerServices.AddSingleton<Reeve.Application.Abstractions.IKnownSecretRegistry>(new Reeve.Infrastructure.Observability.KnownSecretRegistry());
            ownerServices.AddScoped<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator, Reeve.Infrastructure.Tests.Fakes.InMemoryInstanceConfigWriteCoordinator>();
            ownerServices.AddSingleton(IngestViewCaching.Standalone(Substitute.For<ISystemClock>()));
            var ownerProvider = ownerServices.BuildServiceProvider();

            if (withLink)
            {
                var ownerLink = BuildLink(
                    scopeFactory: ownerProvider.GetRequiredService<IServiceScopeFactory>(),
                    channel: new RelayingSidecarChannel(world, bridgeOnline),
                    time: ownerTime);
                ownerLink.SetCommissioningReplyTimeoutForTest(300);
                ownerLink.SetPublishObserverForTest((_, _) => { });
                world.OwnerLink = ownerLink;
            }

            var ownerHost = NewHostWith(
                new MatterBridgeInboundFrameRelay(
                    broker.BusFor("replica-b"), NullLogger<MatterBridgeInboundFrameRelay>.Instance),
                scopeFactory: ownerProvider.GetRequiredService<IServiceScopeFactory>());
            if (withLink)
            {
                ownerHost.AttachLinkForTest(world.OwnerLink);
            }
            await ownerHost.StartAsync(CancellationToken.None);

            world.Ask.Owner = MatterBridgeLinkAskKit.Handler(ownerHost, envelope, "replica-b");

            world.ownerHost = ownerHost;
            world.ownerProvider = ownerProvider;
            return world;
        }

        public void RespondToCommissioningRequestWith(Func<MatterBridgeCommissioningRequest, MatterBridgeCommissioningState?> responder) =>
            stateResponse = responder;

        public void RespondToFabricRemovalWith(Func<int, MatterBridgeFabricList?> responder) =>
            fabricListResponse = responder;

        public Task PushFabricListAsync(MatterBridgeFabricList list) =>
            IngestOnSocketHostAsync(MatterBridgeSessionFrames.CreateFabricListData(list));

        public Task SeedStaleProjectionAsync(MatterBridgeCommissioningState stale) =>
            serviceStore.SaveValueAsync(
                MatterBridgeWellKnownIds.SettingsKey,
                MatterBridgeIntegrationHost.RunningLink.CommissioningProjectionKey,
                stale,
                DateTimeOffset.UtcNow.AddMinutes(-20),
                CancellationToken.None);

        internal void OnFrameSentDown(SessionEnvelope frame)
        {
            if (MatterBridgeSessionFrames.TryReadCommissioningRequest(frame) is not { IsSuccess: true, Payload: { } request })
            {
                return;
            }
            CommissioningRequestsSentDown.Add(request);

            if (request.Action == "remove-fabric" && request.FabricIndex is int index)
            {
                if (fabricListResponse?.Invoke(index) is { } list)
                {
                    IngestOnSocketHost(list);
                }
            }
            else if (stateResponse?.Invoke(request) is { } state)
            {
                IngestOnSocketHost(state);
            }

            CommandsSentDown.Set(request);
        }

        public async ValueTask DisposeAsync()
        {
            if (ownerHost is not null)
            {
                await ownerHost.DisposeAsync();
                await ownerProvider.DisposeAsync();
            }
            await nonOwnerHost.DisposeAsync();
            serviceDb.Dispose();
        }

        private void IngestOnSocketHost(MatterBridgeFabricList list) =>
            IngestOnSocketHost(MatterBridgeSessionFrames.CreateFabricListData(list));

        private void IngestOnSocketHost(MatterBridgeCommissioningState state) =>
            IngestOnSocketHost(MatterBridgeSessionFrames.CreateCommissioningStateData(state));

        private void IngestOnSocketHost(SessionEnvelope frame) =>
            nonOwnerHost.IngestDataAsync(frame).AsTask().GetAwaiter().GetResult();

        private async Task IngestOnSocketHostAsync(SessionEnvelope frame) =>
            await nonOwnerHost.IngestDataAsync(frame).ConfigureAwait(false);

        private sealed class RelayingSidecarChannel(TwoReplicaWorld world, bool online) : IMatterBridgeSessionChannel
        {
            public Guid SessionId { get; set; } = Guid.NewGuid();
            public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default) =>
                ValueTask.FromResult<Guid?>(online ? SessionId : null);

            public ValueTask<bool> SendCommandAsync(SessionEnvelope command, CancellationToken cancellationToken = default)
            {
                if (!online)
                {
                    return ValueTask.FromResult(false);
                }
                world.OnFrameSentDown(command);
                return ValueTask.FromResult(true);
            }
        }
    }

    private sealed record ServiceHarness(
        MatterBridgeIntegrationService Service,
        IMatterBridgeIntegrationHost Host,
        IMatterBridgeLinkClient LinkClient);

    private static ServiceHarness BuildService(bool isOwner)
    {
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var store = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var host = Substitute.For<IMatterBridgeIntegrationHost>();
        var gate = Substitute.For<IMatterBridgeLinkGate>();
        gate.IsOwner.Returns(isOwner);
        var linkClient = Substitute.For<IMatterBridgeLinkClient>();

        var service = new MatterBridgeIntegrationService(
            db, store, Substitute.For<IAuthorizationService>(), clock, host, gate,
            Substitute.For<IDeviceService>(), Substitute.For<IDeviceExposureMetadataStore>(),
            linkClient,
            new Reeve.Infrastructure.Tests.Fakes.PassThroughConfigChangeWriter(),
            NullLogger<MatterBridgeIntegrationService>.Instance);
        return new ServiceHarness(service, host, linkClient);
    }

    private static ReeveDbContext NewSharedDb(string name) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(name).Options);

    private static MatterBridgeIntegrationHost NewHost(
        FakeClusterBroker broker,
        string replicaId,
        out MatterBridgeInboundFrameRelay inboundRelay,
        CapturingLoggerProvider? loggerProvider = null)
    {
        inboundRelay = new MatterBridgeInboundFrameRelay(
            broker.BusFor(replicaId), NullLogger<MatterBridgeInboundFrameRelay>.Instance);
        return NewHostWith(inboundRelay,
            hostLogger: loggerProvider?.CreateLogger<MatterBridgeIntegrationHost>());
    }

    private static MatterBridgeIntegrationHost NewHostWith(
        IMatterBridgeInboundFrameRelay inboundRelay,
        IServiceScopeFactory? scopeFactory = null,
        ILogger<MatterBridgeIntegrationHost>? hostLogger = null)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        return new MatterBridgeIntegrationHost(
            scopeFactory ?? IngestViewCaching.SinkScopeFactory(clock),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            Substitute.For<IPluginDeviceOwnershipIndex>(),
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            clock,
            Substitute.For<IMatterBridgeLinkGate>(),
            Substitute.For<IMatterBridgeSessionChannel>(),
            inboundRelay,
            new LocalMatterBridgeLiveStateRelay(),
            new LocalMatterBridgeButtonPressRelay(),
            Substitute.For<IMatterBridgeLiveStateReader>(), Substitute.For<Reeve.Infrastructure.Cluster.IOwnershipCoordinationMode>(),
            Substitute.For<Reeve.Application.Devices.IDeviceAccessChangeSource>(),
            Substitute.For<IClusterGenerations>(), MatterGenerationRig.Scopes(), new MatterBridgeStateSignal(), new PressMetricsProbe().Metrics,
            hostLogger ?? NullLogger<MatterBridgeIntegrationHost>.Instance);
    }

    private static MatterBridgeIntegrationHost.RunningLink BuildLink(
        IDeviceControlAccess? control = null,
        IServiceScopeFactory? scopeFactory = null,
        IMatterBridgeSessionChannel? channel = null,
        IDeviceReadAccess? readAccess = null,
        IMatterBridgeLiveStateRelay? liveStateRelay = null,
        IMatterBridgeLiveStateReader? liveStateReader = null,
        InfrastructureTypedDeviceStateFeed? typedFeed = null,
        IMatterBridgeButtonPressRelay? pressRelay = null,
        bool clustered = false,
        Func<bool>? isOwner = null,
        Reeve.Application.Telemetry.DomainMetrics? metrics = null,
        InfrastructureDeviceEventFeed? eventFeed = null,
        TimeProvider? time = null)
    {
        var read = readAccess ?? Substitute.For<IDeviceReadAccess>();
        read.TypedStateFeed.Returns(typedFeed ?? new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance));
        var options = new MatterBridgeOptions(Enabled: true, InstanceId: "matter-bridge-test", BridgeIdentityId: BridgeIdentityId);
        var scenes = Substitute.For<ISceneControlAccess>();
        var stateReader = liveStateReader ?? new MutableLiveStateReader();
        var derived = new DerivedMatterGenerations(BridgeIdentityId, options, read, scenes, () => new HashSet<Guid>());
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var scopes = scopeFactory ?? IngestViewCaching.SinkScopeFactory(clock);
        eventFeed ??= new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);

        return new MatterBridgeIntegrationHost.RunningLink(
            options,
            new MinimalHostServices(derived.Read, control ?? Substitute.For<IDeviceControlAccess>(), scenes),
            scopes,
            clock,
            new InfrastructureDeviceEventSink(
                MatterBridgeWellKnownIds.MatterBridge,
                scopes,
                IngestViewCaching.Standalone(clock),
                new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
                new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
                eventFeed,
                clock,
                NullLogger<InfrastructureDeviceEventSink>.Instance),
            eventFeed,
            typedFeed ?? new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            liveStateRelay ?? new LocalMatterBridgeLiveStateRelay(),
            pressRelay ?? new LocalMatterBridgeButtonPressRelay(),
            stateReader,
            derived, MatterGenerationRig.Scopes(), clustered,
            () => { },
            isOwner ?? (() => true),
            metrics ?? new PressMetricsProbe().Metrics,
            _ => Task.CompletedTask,
            channel ?? Substitute.For<IMatterBridgeSessionChannel>(),
            NullLogger<MatterBridgeIntegrationHost.RunningLink>.Instance)
        {
            TimeProvider = time ?? TimeProvider.System,
        };
    }

    private static IDeviceReadAccess ExposedRead(Guid deviceId, out Func<int> readCount, DeviceType type = DeviceType.Light)
    {
        var count = 0;
        readCount = () => Volatile.Read(ref count);
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref count);
            IReadOnlyCollection<TypedDeviceSummaryResponse> devices = [new TypedDeviceSummaryResponse(
                Id: deviceId, SourceId: "src:" + deviceId.ToString("N"), FriendlyName: "Lamp", DeviceType: type.ToString(),
                Availability: "Online", RoomId: null, RoomName: null, CategoryId: null, CategoryKey: null,
                CategoryName: null, CapturedAtUtc: DateTimeOffset.UnixEpoch, LastSeenAtUtc: DateTimeOffset.UnixEpoch,
                Freshness: "Fresh", IsControllable: true,
                EffectiveAccess: new EffectiveDeviceAccessResponse(Guid.Empty, true, true, "Role", null, false, true),
                UnmappedProperties: [], Capabilities: null,
                AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(type, []), CanonicalState: null)];
            return Task.FromResult(devices);
        });
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?> { [deviceId] = JsonDocument.Parse("{\"isExposed\":true}") }));
        read.DeviceMetadata.Returns(metadata);
        return read;
    }

    private static TypedDeviceSnapshot Snapshot(Guid id, DateTimeOffset capturedAtUtc) =>
        new(id, "source:" + id.ToString("N"), "Light", true, new Dictionary<string, JsonElement>(), capturedAtUtc);

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> State(bool on) =>
        new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: on) };

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        try { await Spin.UntilAsync(predicate, TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { }
        predicate().Should().BeTrue("the asynchronous cross-replica action should complete within the test bound");
    }

    private static async Task SettleAsync(MatterBridgeLiveStateForwarder forwarder)
    {
        var requested = forwarder.RequestPass();
        await Spin.UntilAsync(() => forwarder.ParkedPassRequest >= requested, TimeSpan.FromSeconds(30));
    }

    private static async Task SettlePressesAsync(MatterBridgeLiveStateForwarder forwarder)
    {
        var requested = forwarder.RequestPressPass();
        await Spin.UntilAsync(() => forwarder.PressPassesHandled >= requested, TimeSpan.FromSeconds(30));
    }

    private static Task BoundedAsync(Task task) => task.WaitAsync(TimeSpan.FromSeconds(5));

    private static Task BoundedAsync(ValueTask task) => task.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    private static Task<T> BoundedAsync<T>(ValueTask<T> task) => task.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    private sealed class MutableLiveStateReader : IMatterBridgeLiveStateReader
    {
        private int probeCount;
        private int readCount;
        public int ProbeCount => Volatile.Read(ref probeCount);
        public int ReadCount => Volatile.Read(ref readCount);
        public ConcurrentDictionary<Guid, MatterBridgeLiveStateProbe> Probes { get; } = new();
        public ConcurrentDictionary<Guid, MatterBridgeLiveState> States { get; } = new();
        public Task<IReadOnlyDictionary<Guid, MatterBridgeSnapshotContent>> ReadSnapshotContentAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, MatterBridgeSnapshotContent>>(new Dictionary<Guid, MatterBridgeSnapshotContent>());
        public Task<IReadOnlyDictionary<Guid, MatterBridgeLiveStateProbe>> ProbeAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            Interlocked.Increment(ref probeCount);
            return Task.FromResult<IReadOnlyDictionary<Guid, MatterBridgeLiveStateProbe>>(Probes.Where(pair => ids.Contains(pair.Key)).ToDictionary());
        }
        public Task<IReadOnlyDictionary<Guid, MatterBridgeLiveState>> ReadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            Interlocked.Increment(ref readCount);
            return Task.FromResult<IReadOnlyDictionary<Guid, MatterBridgeLiveState>>(States.Where(pair => ids.Contains(pair.Key)).ToDictionary());
        }
    }

    private sealed class RecordingSession : IMatterBridgeSessionChannel
    {
        public Guid SessionId { get; set; } = Guid.NewGuid();
        public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken ct = default) => ValueTask.FromResult<Guid?>(SessionId);
        public ValueTask<bool> SendCommandAsync(SessionEnvelope command, CancellationToken ct = default) => ValueTask.FromResult(true);
    }


    private sealed class MinimalHostServices(IDeviceReadAccess read, IDeviceControlAccess control, ISceneControlAccess scenes)
        : IPluginHostServices
    {
        public IPluginAuditSink AuditSink { get; } = Substitute.For<IPluginAuditSink>();
        public IDeviceEventSink DeviceEvents { get; } = Substitute.For<IDeviceEventSink>();
        public Microsoft.Extensions.Caching.Memory.IMemoryCache Cache { get; } =
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        public ILogger Logger => NullLogger.Instance;
        public Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry IssueRegistry { get; } =
            Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>();
        public IPluginDataProtector DataProtector { get; } = Substitute.For<IPluginDataProtector>();
        public string ReplicaId => "test-replica";
        public IReadOnlyCollection<string> GrantedPermissions =>
            [PluginPermissions.DevicesRead, PluginPermissions.DevicesControl, PluginPermissions.ScenesControl, PluginPermissions.Settings];
        public PluginDeviceTypeScope GrantedDeviceTypes => PluginDeviceTypeScope.AllTypes;

        public T? TryGet<T>() where T : class
        {
            if (typeof(T) == typeof(IDeviceReadAccess)) return (T)read;
            if (typeof(T) == typeof(IDeviceControlAccess)) return (T)control;
            if (typeof(T) == typeof(ISceneControlAccess)) return (T)scenes;
            return null;
        }
    }

    private sealed class Signal<T>
    {
        private readonly object gate = new();
        private readonly Queue<T> ready = new();
        private TaskCompletionSource<T>? waiting;

        public void Set(T value)
        {
            TaskCompletionSource<T>? toComplete = null;
            lock (gate)
            {
                if (waiting is { } current)
                {
                    waiting = null;
                    toComplete = current;
                }
                else
                {
                    ready.Enqueue(value);
                }
            }
            toComplete?.TrySetResult(value);
        }

        public Task<T> NextAsync()
        {
            lock (gate)
            {
                if (ready.Count > 0)
                {
                    return Task.FromResult(ready.Dequeue());
                }
                return (waiting ??= new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
        }
    }

    internal sealed class FakeClusterBroker
    {
        private readonly ConcurrentDictionary<Guid, Subscription> subscriptions = new();
        private int publishCount;
        private long lastReceiverCount;

        public int PublishCount => Volatile.Read(ref publishCount);
        public long LastReceiverCount => Interlocked.Read(ref lastReceiverCount);
        public int SubscriptionCount => subscriptions.Count;

        public bool DropInboundFrames { get; set; }
        public bool DropLiveStateFrames { get; set; }

        public IClusterBus BusFor(string replicaId) => new ReplicaBus(this, replicaId);

        public async Task ReconcileAsync(string replicaId, string channel)
        {
            foreach (var subscription in subscriptions.Values.Where(item => item.ReplicaId == replicaId && item.Channel == channel))
                if (subscription.Reconcile is not null) await subscription.Reconcile(CancellationToken.None);
        }

        private sealed record Subscription(string Channel, string ReplicaId, Type PayloadType,
            Func<object, CancellationToken, Task> Handler, Func<CancellationToken, Task>? Reconcile);

        private async Task<long> PublishCountedAsync(string originReplicaId, string channel, object payload, CancellationToken ct)
        {
            Interlocked.Increment(ref publishCount);
            if (DropInboundFrames && channel == ClusterChannels.MatterBridgeInboundFrame)
            {
                return 0;
            }
            if (DropLiveStateFrames && channel == ClusterChannels.MatterBridgeLiveState) return 0;

            var json = JsonSerializer.Serialize(payload, payload.GetType(), JsonSerializerOptionsDefaults.CanonicalWire);
            var allReceivers = subscriptions.Values.Where(s => s.Channel == channel).ToArray();
            var targets = allReceivers
                .Where(s => !string.Equals(s.ReplicaId, originReplicaId, StringComparison.Ordinal))
                .ToArray();

            foreach (var target in targets)
            {
                var revived = JsonSerializer.Deserialize(json, target.PayloadType, JsonSerializerOptionsDefaults.CanonicalWire)!;
                await target.Handler(revived, ct);
            }
            var receiverCount = targets.Select(target => target.ReplicaId).Distinct(StringComparer.Ordinal).LongCount();
            Interlocked.Exchange(ref lastReceiverCount, receiverCount);
            return receiverCount;
        }

        private sealed class ReplicaBus(FakeClusterBroker broker, string replicaId) : IClusterBus
        {
            public async Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
                _ = await broker.PublishCountedAsync(replicaId, channel, payload!, cancellationToken);

            public Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
                broker.PublishCountedAsync(replicaId, channel, payload!, cancellationToken);

            public IDisposable Subscribe<T>(string channel, Func<T, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null)
            {
                var key = Guid.NewGuid();
                broker.subscriptions[key] = new Subscription(channel, replicaId, typeof(T),
                    (payload, ct) => handler((T)payload, ct), onReconcile);
                return new Unsubscriber(broker, key);
            }
        }

        private sealed class Unsubscriber(FakeClusterBroker broker, Guid key) : IDisposable
        {
            public void Dispose() => broker.subscriptions.TryRemove(key, out _);
        }
    }

    private sealed class CapturingLoggerProvider
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Message)> Captured = new();

        public IReadOnlyList<(LogLevel Level, string Message)> Entries => Captured.ToList();

        public ILogger<T> CreateLogger<T>() => new Capturing<T>(this);

        private sealed class Capturing<T>(CapturingLoggerProvider owner) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Captured.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
