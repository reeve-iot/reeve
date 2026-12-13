using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Cameras;
using IDeviceAccessChangeSource = Reeve.Application.Devices.IDeviceAccessChangeSource;
using Reeve.Application.Integrations;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Adapters.Protocol;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Infrastructure.Tests.Plugins.Cluster;
using Spin = Reeve.Infrastructure.Tests.Plugins.Spin;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed partial class MatterBridgeIntegrationHostTests
{
    private static readonly Guid BridgeIdentityId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task Deduplicated_A_B_A_frame_advances_the_held_version_before_a_late_B_arrives()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var relay = new RecordingLiveStateRelay();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateRelay: relay);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.State) frames.Add((MatterBridgeStateMessage)payload!);
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        var on = State(light.Id, light.Id, 5, true);
        await BoundedAsync(relay.RaiseAsync(on));
        await BoundedAsync(relay.RaiseAsync(on with { StateVersion = 7 }));
        await BoundedAsync(relay.RaiseAsync(State(light.Id, light.Id, 6, false)));
        frames.Should().ContainSingle("the v7 report matches held content, but must still advance ordering state");
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Heal_selects_a_device_whose_held_online_flag_differs_from_the_database()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var reader = new MutableLiveStateReader();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateReader: reader, clustered: true);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.State) frames.Add((MatterBridgeStateMessage)payload!);
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        var online = State(light.Id, light.Id, 7, true);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), online.CanonicalState,
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(light.Id, 7), CancellationToken.None);
        await BoundedAsync(link.RebuildOnceAsync(CancellationToken.None));
        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(light.Id, 7, false);
        reader.States[light.Id] = online with { Online = false };
        await BoundedAsync(link.HealLiveStateAsync(CancellationToken.None));
        frames.Select(frame => frame.Availability).Should().Equal("Online", "Offline");
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Heal_sends_state_after_active_source_changes_without_a_new_report()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var reader = new MutableLiveStateReader();
        var relay = new RecordingLiveStateRelay();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateRelay: relay, liveStateReader: reader, clustered: true);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State) frames.Add((MatterBridgeStateMessage)payload!);
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);

        var oldSource = Guid.NewGuid();
        var newSource = Guid.NewGuid();
        await BoundedAsync(relay.RaiseAsync(State(light.Id, oldSource, 5, true)));
        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(newSource, 5, true);
        reader.States[light.Id] = new MatterBridgeLiveState(light.Id, newSource, 5, true, DateTimeOffset.UnixEpoch,
            new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: false) });

        await BoundedAsync(link.HealLiveStateAsync(CancellationToken.None));

        frames.Should().HaveCount(2);
        frames[1].CanonicalState["light.isOn"]!.Toggle.Should().BeFalse();
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Heal_caches_an_unprojectable_state_until_its_probe_changes()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var source = Guid.NewGuid();
        var reader = new MutableLiveStateReader();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateReader: reader, clustered: true);
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, _) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);

        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(source, 3, true);
        await BoundedAsync(link.HealLiveStateAsync(CancellationToken.None));
        reader.ReadCount.Should().Be(2);
        await BoundedAsync(link.HealLiveStateAsync(CancellationToken.None));
        reader.ReadCount.Should().Be(2, "an unchanged unprojectable probe is cached");

        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(source, 4, true);
        reader.States[light.Id] = State(light.Id, source, 4, true);
        await BoundedAsync(link.HealLiveStateAsync(CancellationToken.None));
        reader.ReadCount.Should().Be(3);
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Session_open_after_link_dispose_does_not_throw()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false);
        var host = BuildHostFor(link, new ManualAccessChangeSource());
        await BoundedAsync(link.DisposeAsync());

        var act = () => host.OnBridgeSessionOpened();

        act.Should().NotThrow();
        await BoundedAsync(host.DisposeAsync());
    }

    [Fact]
    public async Task Periodic_heal_does_not_read_devices_while_bridge_session_is_down()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var reader = new MutableLiveStateReader();
        var time = new SignalingTimeProvider(DateTimeOffset.UnixEpoch);
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateReader: reader, time: time,
            periodicInterval: TimeSpan.FromSeconds(45), clustered: true, channel: new OfflineSessionChannel());
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, _) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        await time.TimerRegistered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var readsAfterStart = reader.ReadCount;
        time.Advance(TimeSpan.FromSeconds(45));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 2);
        reader.ReadCount.Should().Be(readsAfterStart);
        reader.ProbeCount.Should().Be(0);
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Reconcile_during_a_heal_queues_an_additional_non_forced_pass()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var source = Guid.NewGuid();
        var reader = new MutableLiveStateReader();
        var relay = new RecordingLiveStateRelay();
        var channel = new FirstStateSendUnavailableChannel();
        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(source, 3, true);
        reader.States[light.Id] = State(light.Id, source, 3, true);
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, channel: channel, liveStateRelay: relay, liveStateReader: reader);
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, _) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await channel.FirstStateAttempt.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await BoundedAsync(relay.RaiseReconcileAsync());
        channel.ReleaseFirstAttempt.TrySetResult();
        await WaitUntilAsync(() => channel.AcceptedStates.Count == 1);

        channel.StateAttemptCount.Should().Be(2);
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Active_source_switch_accepts_a_lower_version_from_the_new_source()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var relay = new RecordingLiveStateRelay();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateRelay: relay);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.State) frames.Add((MatterBridgeStateMessage)payload!);
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        await BoundedAsync(relay.RaiseAsync(State(light.Id, light.Id, 12, true)));
        var newSource = Guid.NewGuid();
        await BoundedAsync(relay.RaiseAsync(State(light.Id, newSource, 1, false)));
        frames.Select(frame => frame.Availability).Should().Equal("Online", "Offline");
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Refused_send_does_not_stop_a_lower_version_from_being_accepted()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var relay = new RecordingLiveStateRelay();
        var channel = new FirstStateSendUnavailableChannel();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateRelay: relay, channel: channel);
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, _) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        var firstSend = relay.RaiseAsync(State(light.Id, light.Id, 10, true));
        await channel.FirstStateAttempt.Task.WaitAsync(TimeSpan.FromSeconds(2));
        channel.ReleaseFirstAttempt.TrySetResult();
        await BoundedAsync(firstSend);
        await BoundedAsync(relay.RaiseAsync(State(light.Id, light.Id, 9, false)));
        await WaitUntilAsync(() => channel.AcceptedStates.Count == 1);
        channel.AcceptedStates.Single().Availability.Should().Be("Offline");
        await BoundedAsync(link.DisposeAsync());
    }

    private static MatterBridgeLiveState State(Guid deviceId, Guid sourceId, long version, bool online) => new(
        deviceId, sourceId, version, online, DateTimeOffset.UnixEpoch,
        new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: online),
        });
    [Fact]
    public async Task Relayed_state_is_subscribed_gated_deduplicated_ordered_and_unsubscribed_with_link()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var relay = new RecordingLiveStateRelay();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateRelay: relay);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.State) frames.Add((MatterBridgeStateMessage)payload!);
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);

        var id = light.Id;
        var t2 = DateTimeOffset.UnixEpoch.AddSeconds(2);
        var first = new MatterBridgeLiveState(id, id, 1, true, t2, new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true),
        });
        await BoundedAsync(relay.RaiseAsync(first));
        await WaitUntilAsync(() => frames.Count == 1);
        await BoundedAsync(relay.RaiseAsync(first with { StateVersion = 2 }));
        frames.Should().ContainSingle();
        var t3 = t2.AddSeconds(1);
        await BoundedAsync(relay.RaiseAsync(first with { StateVersion = 2, CapturedAtUtc = t3, CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: false),
        } }));
        await WaitUntilAsync(() => frames.Count == 2);
        await BoundedAsync(relay.RaiseAsync(first with { CapturedAtUtc = t2, CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true),
        } }));
        frames.Should().HaveCount(2);
        frames[1].SequenceNumber.Should().BeGreaterThan(frames[0].SequenceNumber);
        await BoundedAsync(relay.RaiseAsync(first with { LogicalDeviceId = Guid.NewGuid(), CapturedAtUtc = t3.AddSeconds(1) }));
        frames.Should().HaveCount(2);

        await BoundedAsync(link.DisposeAsync());
        await BoundedAsync(relay.RaiseAsync(first with { CapturedAtUtc = t3.AddSeconds(1) }));
        frames.Should().HaveCount(2);
        relay.SubscriberCount.Should().Be(0);
    }

    [Fact]
    public async Task Equal_state_version_still_sends_an_availability_change()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var relay = new RecordingLiveStateRelay();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateRelay: relay);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State) frames.Add((MatterBridgeStateMessage)payload!);
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var state = new MatterBridgeLiveState(light.Id, light.Id, 1, true, DateTimeOffset.UnixEpoch,
            new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true) });
        await BoundedAsync(relay.RaiseAsync(state));
        await WaitUntilAsync(() => frames.Count == 1);
        await BoundedAsync(relay.RaiseAsync(state with { Online = false }));
        await WaitUntilAsync(() => frames.Count == 2);
        frames[1].Availability.Should().Be("Offline");
        await BoundedAsync(link.DisposeAsync());
    }

    [Theory]
    [InlineData(-600)]
    [InlineData(600)]
    public async Task An_older_state_version_is_never_sent_after_a_newer_one_on_either_path_despite_clock_skew(int skewSeconds)
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var relay = new RecordingLiveStateRelay();
        var channel = new RecordingSessionChannel();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, channel: channel, liveStateRelay: relay);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State && payload is MatterBridgeStateMessage message) frames.Add(message);
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var id = light.Id;
        var start = DateTimeOffset.UtcNow;
        var sourceId = id;
        var older = new MatterBridgeLiveState(id, sourceId, 1, true, start, new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true),
        });
        var newer = older with
        {
            StateVersion = 2,
            CapturedAtUtc = start.AddSeconds(skewSeconds),
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: false),
            },
        };

        await BoundedAsync(relay.RaiseAsync(newer));
        await WaitUntilAsync(() => frames.Count == 1);
        await BoundedAsync(link.PushStateForTestAsync(StateSnapshot(id), new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true),
        }, CancellationToken.None));
        await BoundedAsync(relay.RaiseAsync(older));
        frames.Should().ContainSingle("a lower state version from the same active source is stale on either path");
        frames[0].Timestamp.Should().Be(newer.CapturedAtUtc.ToString("O"));
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Heal_sends_current_database_state_when_a_live_frame_was_lost()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var sourceId = Guid.NewGuid();
        var reader = new MutableLiveStateReader();
        var time = new SignalingTimeProvider(DateTimeOffset.UnixEpoch);
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateReader: reader, time: time,
            periodicInterval: TimeSpan.FromSeconds(45), clustered: true);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State) frames.Add((MatterBridgeStateMessage)payload!);
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(sourceId, 7, true);
        reader.States[light.Id] = new MatterBridgeLiveState(light.Id, sourceId, 7, true, DateTimeOffset.UnixEpoch,
            new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: false) });
        await time.AdvanceUntilHealPassCountAsync(link, 2, TimeSpan.FromSeconds(45));
        await WaitUntilAsync(() => frames.Count == 1);
        frames.Should().ContainSingle();
        frames[0].CanonicalState["light.isOn"]!.Toggle.Should().BeFalse();
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Heal_drops_a_stale_database_read_and_a_rebuild_does_not_clear_the_version_watermark()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var relay = new RecordingLiveStateRelay();
        var reader = new MutableLiveStateReader();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateRelay: relay, liveStateReader: reader,
            time: TimeProvider.System);
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State) frames.Add((MatterBridgeStateMessage)payload!);
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        var current = new MatterBridgeLiveState(light.Id, light.Id, 6, true, DateTimeOffset.UnixEpoch,
            new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: false) });
        await BoundedAsync(relay.RaiseAsync(current));
        frames.Should().ContainSingle();

        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(light.Id, 7, true);
        reader.States[light.Id] = current with { StateVersion = 5, CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true),
        } };
        await BoundedAsync(link.HealLiveStateAsync(CancellationToken.None));
        frames.Should().ContainSingle("the same-source v5 read is below the delivered v6 watermark");

        link.ResetContentDedupBaseline();
        await BoundedAsync(relay.RaiseAsync(current with { StateVersion = 4 }));
        frames.Should().ContainSingle("an exposure rebuild resets dedup state but preserves ordering watermarks");
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Session_open_during_a_heal_queues_a_forced_pass_after_the_unavailable_send()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var sourceId = Guid.NewGuid();
        var reader = new MutableLiveStateReader();
        var channel = new FirstStateSendUnavailableChannel();
        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(sourceId, 3, true);
        reader.States[light.Id] = new MatterBridgeLiveState(light.Id, sourceId, 3, true, DateTimeOffset.UnixEpoch,
            new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true) });
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, channel: channel, liveStateReader: reader);
        await using var host = BuildHostFor(link, new ManualAccessChangeSource());
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await channel.FirstStateAttempt.Task.WaitAsync(TimeSpan.FromSeconds(2));

        host.OnBridgeSessionOpened();
        channel.ReleaseFirstAttempt.TrySetResult();
        await WaitUntilAsync(() => channel.AcceptedStates.Count == 1);

        channel.StateAttemptCount.Should().Be(2, "the forced session-open heal must run after the in-flight pass");
        channel.AcceptedStates.Should().ContainSingle();
    }

    [Fact]
    public async Task Session_open_sends_held_state_to_the_new_bridge_session()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var sourceId = Guid.NewGuid();
        var reader = new MutableLiveStateReader();
        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(sourceId, 3, true);
        reader.States[light.Id] = State(light.Id, sourceId, 3, true);
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateReader: reader,
            channel: new RecordingSessionChannel(), clustered: true);
        await using var host = BuildHostFor(link, new ManualAccessChangeSource());
        var frames = new ConcurrentQueue<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State) frames.Enqueue((MatterBridgeStateMessage)payload!);
        });

        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1 && frames.Count == 1);

        host.OnBridgeSessionOpened();

        await WaitUntilAsync(() => frames.Count == 2);
        frames.Should().HaveCount(2, "the new session needs its own initial state even when Held matches the database");
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Session_open_heal_started_inside_a_scope_runs_outside_that_scope()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var sourceId = Guid.NewGuid();
        var scopes = new AmbientClusterScopes();
        var reader = new MutableLiveStateReader();
        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(sourceId, 3, true);
        reader.States[light.Id] = State(light.Id, sourceId, 3, true);
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateReader: reader,
            channel: new RecordingSessionChannel(), clustered: true);
        await using var host = BuildHostFor(link, new ManualAccessChangeSource());
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, _) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        var scopeAtRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.OnRead = () => scopeAtRead.TrySetResult(scopes.Current is not null);

        using (scopes.BeginUnitOfWork())
        {
            host.OnBridgeSessionOpened();
        }

        (await scopeAtRead.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeFalse();
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Bus_reconcile_triggers_a_live_state_heal()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var relay = new RecordingLiveStateRelay();
        var reader = new MutableLiveStateReader();
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateRelay: relay, liveStateReader: reader,
            clustered: true, periodicInterval: TimeSpan.FromSeconds(45));
        var frames = new List<MatterBridgeStateMessage>();
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
            if (kind == MatterBridgeCommandKinds.State) frames.Add((MatterBridgeStateMessage)payload!);
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        reader.Probes[light.Id] = new MatterBridgeLiveStateProbe(light.Id, 1, true);
        reader.States[light.Id] = new MatterBridgeLiveState(light.Id, light.Id, 1, true, DateTimeOffset.UnixEpoch,
            new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true) });
        await BoundedAsync(relay.RaiseReconcileAsync());
        frames.Should().ContainSingle();
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Single_node_skips_periodic_state_probes()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var reader = new MutableLiveStateReader();
        var time = new SignalingTimeProvider(DateTimeOffset.UnixEpoch);
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, liveStateReader: reader,
            time: time, periodicInterval: TimeSpan.FromSeconds(1), clustered: false);
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, _) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot) snapshotSent.TrySetResult();
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        await time.TimerRegistered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        for (var tick = 0; tick < 5; tick++)
        {
            var timers = time.TimersCreated;
            time.Advance(TimeSpan.FromSeconds(1));
            await WaitUntilAsync(() => time.TimersCreated > timers);
        }
        reader.ProbeCount.Should().Be(0, "single-node mode skips both the probe and the periodic probe");
        await BoundedAsync(link.DisposeAsync());
    }

    private sealed class ClusteredHealRig
    {
        public required MatterBridgeIntegrationHost.RunningLink Link { get; init; }
        public required SignalingTimeProvider Time { get; init; }
        public required RecordingSessionChannel Channel { get; init; }
        public required RecordingLiveStateRelay Relay { get; init; }
        public required MutableLiveStateReader Reader { get; init; }
        public required TypedDeviceSummaryResponse Light { get; init; }
        public required MatterBridgeLiveState Live { get; init; }
        public List<MatterBridgeStateMessage> Frames { get; } = new();
        public int SnapshotCount;
    }

    private static async Task<ClusteredHealRig> StartHealRigAsync(bool clustered)
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var sourceId = Guid.NewGuid();
        var reader = new MutableLiveStateReader();
        var relay = new RecordingLiveStateRelay();
        var channel = new RecordingSessionChannel();
        var time = new SignalingTimeProvider(DateTimeOffset.UnixEpoch);
        var link = BuildLink(ExposedLightRead(light, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, channel: channel, liveStateRelay: relay, liveStateReader: reader,
            time: time, periodicInterval: TimeSpan.FromSeconds(45), clustered: clustered);
        var live = new MatterBridgeLiveState(light.Id, sourceId, 7, true, DateTimeOffset.UnixEpoch,
            new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: false) });
        var rig = new ClusteredHealRig { Link = link, Time = time, Channel = channel, Relay = relay, Reader = reader, Light = light, Live = live };
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((kind, payload) =>
        {
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot)
            {
                Interlocked.Increment(ref rig.SnapshotCount);
                snapshotSent.TrySetResult();
            }
            if (kind == MatterBridgeCommandKinds.State) rig.Frames.Add((MatterBridgeStateMessage)payload!);
        });
        await BoundedAsync(link.RefreshExposureGateForTestAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await snapshotSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => link.CompletedHealPassCount >= 1);
        await time.TimerRegistered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        return rig;
    }

    private static async Task DeliverLiveStateThatNeverArrivesAsync(ClusteredHealRig rig)
    {
        await BoundedAsync(rig.Relay.RaiseAsync(rig.Live));
        rig.Frames.Should().ContainSingle();
        rig.Reader.Probes[rig.Light.Id] = new MatterBridgeLiveStateProbe(rig.Live.SourceId, rig.Live.StateVersion, true);
        rig.Reader.States[rig.Light.Id] = rig.Live;
    }

    private static async Task StepAsync(ClusteredHealRig rig, TimeSpan amount)
    {
        var timers = rig.Time.TimersCreated;
        rig.Time.Advance(amount);
        await WaitUntilAsync(() => rig.Time.TimersCreated > timers);
    }

    private static async Task StepProbeIntervalsAsync(ClusteredHealRig rig, int count)
    {
        for (var step = 0; step < count; step++) await StepAsync(rig, TimeSpan.FromSeconds(45));
    }

    [Fact]
    public async Task A_frame_lost_after_it_counted_as_sent_is_resent_once_the_forced_resync_interval_passes()
    {
        var rig = await StartHealRigAsync(clustered: true);
        await DeliverLiveStateThatNeverArrivesAsync(rig);

        await StepProbeIntervalsAsync(rig, 13);
        rig.Frames.Should().ContainSingle("585 s is inside the interval and the probe equals what is held");

        await StepProbeIntervalsAsync(rig, 1);
        rig.Frames.Should().HaveCount(2);
        rig.Frames[1].SequenceNumber.Should().BeGreaterThan(rig.Frames[0].SequenceNumber);
        rig.Frames[1].CanonicalState["light.isOn"]!.Toggle.Should().BeFalse();

        await StepProbeIntervalsAsync(rig, 1);
        rig.Frames.Should().HaveCount(2, "the interval restarts from the forced pass");
        await BoundedAsync(rig.Link.DisposeAsync());
    }

    [Fact]
    public async Task A_new_bridge_session_id_seen_on_two_consecutive_passes_resends_every_exposed_device()
    {
        var rig = await StartHealRigAsync(clustered: true);
        await DeliverLiveStateThatNeverArrivesAsync(rig);

        rig.Channel.SessionId = Guid.NewGuid();
        await StepProbeIntervalsAsync(rig, 1);
        rig.Frames.Should().ContainSingle("the first sighting may precede the bridge's HELLO_ACK, where frames are dropped");

        await StepProbeIntervalsAsync(rig, 1);
        rig.Frames.Should().HaveCount(2);
        rig.Frames[1].SequenceNumber.Should().BeGreaterThan(rig.Frames[0].SequenceNumber);

        await StepProbeIntervalsAsync(rig, 1);
        rig.Frames.Should().HaveCount(2, "the new id is recorded, so the next pass is a normal one");
        await BoundedAsync(rig.Link.DisposeAsync());
    }

    [Fact]
    public async Task A_session_id_that_changes_again_before_it_is_confirmed_waits_for_a_stable_id()
    {
        var rig = await StartHealRigAsync(clustered: true);
        await DeliverLiveStateThatNeverArrivesAsync(rig);

        rig.Channel.SessionId = Guid.NewGuid();
        await StepProbeIntervalsAsync(rig, 1);
        rig.Channel.SessionId = Guid.NewGuid();
        await StepProbeIntervalsAsync(rig, 1);
        rig.Frames.Should().ContainSingle("each id was seen once");

        await StepProbeIntervalsAsync(rig, 1);
        rig.Frames.Should().HaveCount(2);
        await BoundedAsync(rig.Link.DisposeAsync());
    }

    [Fact]
    public async Task An_unchanged_bridge_session_id_sends_no_state_frames_on_periodic_passes()
    {
        var rig = await StartHealRigAsync(clustered: true);
        await DeliverLiveStateThatNeverArrivesAsync(rig);

        await StepProbeIntervalsAsync(rig, 13);
        rig.Frames.Should().ContainSingle();
        await BoundedAsync(rig.Link.DisposeAsync());
    }

    [Fact]
    public async Task A_forced_resend_whose_sends_all_fail_is_retried_on_the_next_pass_for_a_new_session()
    {
        var rig = await StartHealRigAsync(clustered: true);
        await DeliverLiveStateThatNeverArrivesAsync(rig);

        rig.Channel.Accept = false;
        rig.Channel.SessionId = Guid.NewGuid();
        await StepProbeIntervalsAsync(rig, 2);
        rig.Frames.Should().HaveCount(2, "the forced resend was attempted and refused");

        rig.Channel.Accept = true;
        await StepProbeIntervalsAsync(rig, 1);
        rig.Frames.Should().HaveCount(3, "the new id was not recorded, so the next pass forces again");

        await StepProbeIntervalsAsync(rig, 1);
        rig.Frames.Should().HaveCount(3);
        await BoundedAsync(rig.Link.DisposeAsync());
    }

    [Fact]
    public async Task A_forced_resync_whose_sends_all_fail_does_not_restart_the_interval()
    {
        var rig = await StartHealRigAsync(clustered: true);
        await DeliverLiveStateThatNeverArrivesAsync(rig);

        rig.Channel.Accept = false;
        await StepProbeIntervalsAsync(rig, 14);
        rig.Frames.Should().HaveCount(2, "the interval passed and the resend was refused");

        rig.Channel.Accept = true;
        await StepProbeIntervalsAsync(rig, 1);
        rig.Frames.Should().HaveCount(3, "the interval still counts from the last forced pass that delivered");
        await BoundedAsync(rig.Link.DisposeAsync());
    }

    [Fact]
    public async Task Single_node_never_runs_a_forced_resync()
    {
        var rig = await StartHealRigAsync(clustered: false);
        await DeliverLiveStateThatNeverArrivesAsync(rig);

        var snapshots = Volatile.Read(ref rig.SnapshotCount);
        await StepAsync(rig, TimeSpan.FromMinutes(11));
        Volatile.Read(ref rig.SnapshotCount).Should().BeGreaterThan(snapshots, "the periodic rebuild ran");
        rig.Frames.Should().ContainSingle();
        await BoundedAsync(rig.Link.DisposeAsync());
    }

    [Fact]
    public async Task Expose_set_is_the_intersection_of_visible_exposed_and_eligible_plus_scenes()
    {
        var light = SummaryFor("Living Room Light", DeviceType.Light);
        var coordinator = SummaryFor("Zigbee Hub", DeviceType.Coordinator);
        var unexposedLock = SummaryFor("Front Door", DeviceType.Lock);

        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Of(light, coordinator, unexposedLock));

        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?>
            {
                [light.Id] = Exposed(true),
                [coordinator.Id] = Exposed(true),
                [unexposedLock.Id] = Exposed(false),
            }));
        read.DeviceMetadata.Returns(metadata);

        var scenes = Substitute.For<ISceneControlAccess>();
        var sceneId = Guid.NewGuid();
        ConfigureSceneList(scenes, [new SceneSummary(sceneId, "Movie Night")]);

        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false,
            liveStateReader: new EmptyLiveStateReader { ExposedScenes = { sceneId } });

        var set = await link.BuildExposeSetAsync(CancellationToken.None);

        set.Should().ContainSingle(d => d.LogicalDeviceId == light.Id.ToString());
        set.Should().NotContain(d => d.LogicalDeviceId == unexposedLock.Id.ToString());
        set.Should().NotContain(d => d.LogicalDeviceId == coordinator.Id.ToString());

        set.Should().ContainSingle(d => d.LogicalDeviceId == sceneId.ToString()
            && d.DeviceType == DeviceType.Unknown
            && d.UnmappedProperties!.Any(p => p.Key == "reeve.sceneId" && p.CurrentValue == sceneId.ToString()));
    }

    [Fact]
    public async Task A_retired_device_never_enters_the_expose_set_even_when_flagged_exposed()
    {
        var active = SummaryFor("Kitchen", DeviceType.Switch);
        var retired = SummaryFor("Kitchen (old)", DeviceType.Outlet) with { RetiredAtUtc = DateTimeOffset.UtcNow };
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of(active, retired));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?> { [active.Id] = Exposed(true), [retired.Id] = Exposed(true) }));
        read.DeviceMetadata.Returns(metadata);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);

        var set = await BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false)
            .BuildExposeSetAsync(CancellationToken.None);

        set.Should().ContainSingle(d => d.LogicalDeviceId == active.Id.ToString());
        set.Should().NotContain(d => d.LogicalDeviceId == retired.Id.ToString());
    }

    [Fact]
    public async Task Coordinator_enters_the_expose_set_only_when_opted_in()
    {
        var coordinator = SummaryFor("Zigbee Hub", DeviceType.Coordinator);
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of(coordinator));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?> { [coordinator.Id] = Exposed(true) }));
        read.DeviceMetadata.Returns(metadata);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);

        var optedIn = await BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: true)
            .BuildExposeSetAsync(CancellationToken.None);
        optedIn.Should().ContainSingle(d => d.LogicalDeviceId == coordinator.Id.ToString());

        var off = await BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false)
            .BuildExposeSetAsync(CancellationToken.None);
        off.Should().NotContain(d => d.LogicalDeviceId == coordinator.Id.ToString());
    }

    [Fact]
    public async Task Expose_snapshot_is_pushed_DOWN_as_a_matterBridge_expose_snapshot_COMMAND_frame()
    {
        var light = SummaryFor("Living Room Light", DeviceType.Light);
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of(light));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?> { [light.Id] = Exposed(true) }));
        read.DeviceMetadata.Returns(metadata);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false);

        var sent = new List<(string CommandKind, object? Payload)>();
        link.SetPublishObserverForTest((commandKind, payload) => sent.Add((commandKind, payload)));

        await link.RebuildOnceAsync(CancellationToken.None);

        var snapshotSend = sent.Should().ContainSingle(s => s.CommandKind == MatterBridgeCommandKinds.ExposeSnapshot).Subject;
        var snapshot = snapshotSend.Payload.Should().BeOfType<MatterBridgeExposeSnapshot>().Subject;
        snapshot.Devices.Should().ContainSingle(d => d.LogicalDeviceId == light.Id.ToString());
        snapshot.Revision.Should().BeGreaterThan(0);
    }
    [Fact]
    public async Task An_exported_disabled_scene_is_retained_and_a_deleted_one_is_in_neither_list()
    {
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of());
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, JsonDocument?>());
        read.DeviceMetadata.Returns(metadata);
        var on = new SceneSummary(Guid.NewGuid(), "Movie Night");
        var off = new SceneSummary(Guid.NewGuid(), "Away", Enabled: false);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, [on, off]);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false,
            liveStateReader: new EmptyLiveStateReader { ExposedScenes = { on.Id, off.Id } });

        var disabled = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);
        disabled.Devices.Select(d => d.LogicalDeviceId).Should().Equal(on.Id.ToString());
        disabled.RetainedDeviceIds.Should().Equal(off.Id.ToString());

        ConfigureSceneList(scenes, [on]);
        var deleted = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);
        deleted.Devices.Select(d => d.LogicalDeviceId).Should().Equal(on.Id.ToString());
        deleted.RetainedDeviceIds.Should().BeNull();
    }

    [Fact]
    public async Task A_scene_that_is_not_exported_is_absent_and_not_retained_whether_enabled_or_not()
    {
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of());
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, JsonDocument?>());
        read.DeviceMetadata.Returns(metadata);
        var exported = new SceneSummary(Guid.NewGuid(), "Movie Night");
        var enabledNotExported = new SceneSummary(Guid.NewGuid(), "Reading");
        var disabledNotExported = new SceneSummary(Guid.NewGuid(), "Away", Enabled: false);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, [exported, enabledNotExported, disabledNotExported]);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false,
            liveStateReader: new EmptyLiveStateReader { ExposedScenes = { exported.Id } });

        var snapshot = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);

        snapshot.Devices.Select(d => d.LogicalDeviceId).Should().Equal(exported.Id.ToString());
        snapshot.RetainedDeviceIds.Should().BeNull();
    }

    [Fact]
    public async Task Every_scene_is_absent_until_the_operator_exports_one()
    {
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of());
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, JsonDocument?>());
        read.DeviceMetadata.Returns(metadata);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, [new SceneSummary(Guid.NewGuid(), "Movie Night")]);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false);

        var snapshot = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);

        snapshot.Devices.Should().BeEmpty();
        snapshot.RetainedDeviceIds.Should().BeNull();
    }

    [Fact]
    public void The_retained_ids_are_left_off_the_wire_when_there_are_none_so_an_older_bridge_reads_the_same_frame()
    {
        var none = MatterBridgeSessionFrames.CreateExposeSnapshotCommand(new MatterBridgeExposeSnapshot([], 1));
        var some = MatterBridgeSessionFrames.CreateExposeSnapshotCommand(new MatterBridgeExposeSnapshot([], 2, ["scene-1"]));

        none.Payload!.Value.GetRawText().Should().NotContain("retainedDeviceIds");
        some.Payload!.Value.GetRawText().Should().Contain("retainedDeviceIds");
        MatterBridgeSessionFrames.TryReadExposeSnapshot(some).Payload!.RetainedDeviceIds.Should().Equal("scene-1");
    }
    [Fact]
    public async Task A_failed_device_list_publishes_no_snapshot_instead_of_one_without_the_devices()
    {
        var light = SummaryFor("Living Room Light", DeviceType.Light);
        var failing = true;
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(_ => failing
            ? Task.FromException<IReadOnlyCollection<Reeve.Contracts.Devices.DeviceSummary>>(new InvalidOperationException("device store down"))
            : Task.FromResult(MatterBridgeFacadeRecords.Of(light)));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?> { [light.Id] = Exposed(true) }));
        read.DeviceMetadata.Returns(metadata);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false);
        var sent = new List<(string CommandKind, object? Payload)>();
        link.SetPublishObserverForTest((commandKind, payload) => sent.Add((commandKind, payload)));

        var failed = async () => await link.RebuildOnceAsync(CancellationToken.None);
        await failed.Should().ThrowAsync<InvalidOperationException>();
        sent.Should().BeEmpty();

        failing = false;
        await link.RebuildOnceAsync(CancellationToken.None);
        sent.Should().ContainSingle(s => s.CommandKind == MatterBridgeCommandKinds.ExposeSnapshot)
            .Subject.Payload.Should().BeOfType<MatterBridgeExposeSnapshot>()
            .Which.Devices.Should().ContainSingle(d => d.LogicalDeviceId == light.Id.ToString());
    }
    [Fact]
    public async Task Inbound_canonical_command_DATA_actuates_and_replies_with_a_command_response_COMMAND()
    {
        var deviceId = Guid.NewGuid();
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Accepted(deviceId));

        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false);

        var responses = new List<(string CommandKind, MatterBridgeCommandResponse Response)>();
        link.SetPublishObserverForTest((commandKind, payload) =>
        {
            if (payload is MatterBridgeCommandResponse r) responses.Add((commandKind, r));
        });

        var request = new CanonicalDeviceCommandRequest(DeviceType.Light,
            [new DeviceCommandValue("light.isOn", CapabilityKind.Toggle, BoolValue: true)]);
        var command = new MatterBridgeCanonicalCommand("corr-rt-1", deviceId.ToString(), FabricIndex: 2, request);

        await link.IngestDataForTestAsync(MatterBridgeDataKinds.CanonicalCommand, command);

        await control.Received(1).SendCanonicalCommandForUserAsync(
            BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
        var reply = responses.Should().ContainSingle(r => r.CommandKind == MatterBridgeCommandKinds.CommandResponse).Subject;
        reply.Response.CorrelationId.Should().Be("corr-rt-1");
        reply.Response.Success.Should().BeTrue();
    }

    [Fact]
    public async Task Inbound_canonical_command_routes_on_the_fixed_bridge_identity()
    {
        var deviceId = Guid.NewGuid();
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Accepted(deviceId));

        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false);

        var request = new CanonicalDeviceCommandRequest(DeviceType.Light,
            [new DeviceCommandValue("light.isOn", CapabilityKind.Toggle, BoolValue: true)]);
        var command = new MatterBridgeCanonicalCommand("corr-1", deviceId.ToString(), FabricIndex: 2, request);

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), command);

        await control.Received(1).SendCanonicalCommandForUserAsync(
            BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Duplicate_inbound_command_with_the_same_correlationId_executes_the_apply_only_once()
    {
        var deviceId = Guid.NewGuid();
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Accepted(deviceId));

        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false);

        var request = new CanonicalDeviceCommandRequest(DeviceType.Light,
            [new DeviceCommandValue("light.isOn", CapabilityKind.Toggle, BoolValue: true)]);
        var command = new MatterBridgeCanonicalCommand("dup-corr-1", deviceId.ToString(), FabricIndex: 2, request);

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), command);
        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), command);

        await control.Received(1).SendCanonicalCommandForUserAsync(
            BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Duplicate_inbound_command_re_emits_the_cached_response()
    {
        var deviceId = Guid.NewGuid();
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Accepted(deviceId));

        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false);

        var responses = new List<MatterBridgeCommandResponse>();
        link.SetPublishObserverForTest((_, payload) =>
        {
            if (payload is MatterBridgeCommandResponse r) responses.Add(r);
        });

        var request = new CanonicalDeviceCommandRequest(DeviceType.Light,
            [new DeviceCommandValue("light.isOn", CapabilityKind.Toggle, BoolValue: true)]);
        var command = new MatterBridgeCanonicalCommand("dup-corr-2", deviceId.ToString(), FabricIndex: 2, request);

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), command);
        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), command);

        responses.Should().HaveCount(2);
        responses.Should().NotBeEmpty().And.OnlyContain(r => r.CorrelationId == "dup-corr-2" && r.Success);
    }

    [Fact]
    public async Task Distinct_correlationIds_each_execute_their_apply()
    {
        var deviceId = Guid.NewGuid();
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Accepted(deviceId));

        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false);
        var request = new CanonicalDeviceCommandRequest(DeviceType.Light,
            [new DeviceCommandValue("light.isOn", CapabilityKind.Toggle, BoolValue: true)]);

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance),
            new MatterBridgeCanonicalCommand("corr-A", deviceId.ToString(), 2, request));
        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance),
            new MatterBridgeCanonicalCommand("corr-B", deviceId.ToString(), 2, request));

        await control.Received(2).SendCanonicalCommandForUserAsync(
            BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_tenure_is_asked_immediately_before_the_canonical_command_is_sent()
    {
        var deviceId = Guid.NewGuid();
        var order = new List<string>();
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                order.Add("send");
                return MatterBridgeFacadeRecords.Accepted(deviceId);
            });
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false,
            ensureOwner: () => order.Add("check"));

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), LightOn("corr-guard-1", deviceId));

        order.Should().Equal("check", "send");
    }

    [Fact]
    public async Task A_canonical_command_is_not_sent_and_not_answered_when_the_tenure_refuses_the_check()
    {
        var deviceId = Guid.NewGuid();
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Accepted(deviceId));
        var tenure = new TestOwnedContext();
        tenure.Revoke();
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false,
            ensureOwner: tenure.EnsureOwner);
        var responses = new List<MatterBridgeCommandResponse>();
        link.SetPublishObserverForTest((_, payload) =>
        {
            if (payload is MatterBridgeCommandResponse r) responses.Add(r);
        });
        var command = LightOn("corr-guard-2", deviceId);

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), command);

        await control.DidNotReceiveWithAnyArgs().SendCanonicalCommandForUserAsync(default, default, default!, default);
        responses.Should().BeEmpty("a stopped tenure answers nothing; the bridge never resends, so the command is dropped");
    }

    [Fact]
    public async Task A_lost_ownership_the_send_itself_reports_is_answered_as_a_rejection()
    {
        var deviceId = Guid.NewGuid();
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Reeve.Contracts.Devices.DeviceCommandResult>(new OwnershipLostException()));
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false,
            ensureOwner: () => { });
        var responses = new List<MatterBridgeCommandResponse>();
        link.SetPublishObserverForTest((_, payload) =>
        {
            if (payload is MatterBridgeCommandResponse r) responses.Add(r);
        });

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), LightOn("corr-send-lost", deviceId));

        responses.Should().ContainSingle().Which.Success.Should().BeFalse();
    }

    [Fact]
    public async Task No_canonical_command_is_sent_once_the_stop_has_begun_even_while_the_exit_runs_past_the_stop_budget()
    {
        var deviceId = Guid.NewGuid();
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Accepted(deviceId));
        var unit = new MatterBridgeLinkOwnedUnit(new HeldUnitKinds(), NullLogger<MatterBridgeLinkOwnedUnit>.Instance);
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false,
            ensureOwner: unit.EnsureOwner);
        var exitStarted = new TaskCompletionSource();
        var finishExit = new TaskCompletionSource();
        unit.Bind(_ => Task.CompletedTask, async _ =>
        {
            exitStarted.SetResult();
            await finishExit.Task;
        });
        var tenure = new TestOwnedContext(MatterBridgeLinkOwnedUnit.Key);
        using var stop = new CancellationTokenSource();
        await unit.OnAcquiredAsync(tenure, stop.Token);
        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), LightOn("corr-held", deviceId));
        await control.Received(1).SendCanonicalCommandForUserAsync(
            BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());

        tenure.Revoke();
        await stop.CancelAsync();
        var loss = unit.OnLostAsync(tenure);
        await exitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), LightOn("corr-late", deviceId));

        loss.IsCompleted.Should().BeFalse("the exit is still running");
        await control.Received(1).SendCanonicalCommandForUserAsync(
            BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());

        finishExit.SetResult();
        await loss;
        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(link.Instance), LightOn("corr-after", deviceId));
        await control.Received(1).SendCanonicalCommandForUserAsync(
            BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_scene_is_not_activated_when_the_tenure_refuses_the_check()
    {
        var sceneId = Guid.NewGuid();
        var sceneService = Substitute.For<Reeve.Application.Scenes.ISceneService>();
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, [new SceneSummary(sceneId, "Movie Night")]);
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), scenes, false,
            cameraScopeFactory: SceneScopeFactory(sceneService),
            liveStateReader: new EmptyLiveStateReader { ExposedScenes = { sceneId } },
            ensureOwner: () => throw new OwnershipLostException());

        var responses = new List<MatterBridgeCommandResponse>();
        link.SetPublishObserverForTest((_, payload) =>
        {
            if (payload is MatterBridgeCommandResponse r) responses.Add(r);
        });

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsScene(link.Instance),
            new MatterBridgeSceneActivate("corr-scene-guard", sceneId.ToString(), FabricIndex: 3));

        await sceneService.DidNotReceiveWithAnyArgs().ActivateSceneAsync(default, default, default);
        responses.Should().BeEmpty("a stopped tenure answers nothing");
    }

    [Fact]
    public async Task A_frame_both_links_receive_during_a_hand_over_is_sent_once()
    {
        var deviceId = Guid.NewGuid();
        var control = Substitute.For<IDeviceControlAccess>();
        control
            .SendCanonicalCommandForUserAsync(BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Accepted(deviceId));
        var oldUnit = new MatterBridgeLinkOwnedUnit(new HeldUnitKinds(), NullLogger<MatterBridgeLinkOwnedUnit>.Instance);
        var newUnit = new MatterBridgeLinkOwnedUnit(new HeldUnitKinds(), NullLogger<MatterBridgeLinkOwnedUnit>.Instance);
        oldUnit.Bind(_ => Task.CompletedTask, _ => Task.CompletedTask);
        newUnit.Bind(_ => Task.CompletedTask, _ => Task.CompletedTask);
        using var oldStop = new CancellationTokenSource();
        await oldUnit.OnAcquiredAsync(new TestOwnedContext(MatterBridgeLinkOwnedUnit.Key), oldStop.Token);
        var oldLink = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false,
            ensureOwner: oldUnit.EnsureOwner);
        var newLink = BuildLink(Substitute.For<IDeviceReadAccess>(), control, Substitute.For<ISceneControlAccess>(), false,
            ensureOwner: newUnit.EnsureOwner);

        await oldStop.CancelAsync();
        await newUnit.OnAcquiredAsync(new TestOwnedContext(MatterBridgeLinkOwnedUnit.Key), CancellationToken.None);
        var command = LightOn("corr-broadcast", deviceId);
        await oldLink.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(oldLink.Instance), command);
        await newLink.InvokeMessageAsync(MatterBridgeTopics.CommandsCanonical(newLink.Instance), command);

        await control.Received(1).SendCanonicalCommandForUserAsync(
            BridgeIdentityId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    private static MatterBridgeCanonicalCommand LightOn(string correlationId, Guid deviceId) =>
        new(correlationId, deviceId.ToString(), FabricIndex: 2,
            new CanonicalDeviceCommandRequest(DeviceType.Light,
                [new DeviceCommandValue("light.isOn", CapabilityKind.Toggle, BoolValue: true)]));

    [Fact]
    public async Task Inbound_scene_activate_runs_the_exported_scene_as_the_bridge_identity()
    {
        var sceneId = Guid.NewGuid();
        var (link, sceneService, _) = SceneLink(sceneId, new SceneActivationResult(1, []));

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsScene(link.Instance),
            new MatterBridgeSceneActivate("corr-2", sceneId.ToString(), FabricIndex: 3));

        await sceneService.Received(1).ActivateSceneAsync(BridgeIdentityId, sceneId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Inbound_scene_activate_refuses_a_scene_that_is_not_exported()
    {
        var (link, sceneService, _) = SceneLink(Guid.NewGuid(), new SceneActivationResult(1, []));

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsScene(link.Instance),
            new MatterBridgeSceneActivate("corr-3", Guid.NewGuid().ToString(), FabricIndex: 3));

        await sceneService.DidNotReceiveWithAnyArgs().ActivateSceneAsync(default, default, default);
    }

    [Fact]
    public async Task Inbound_scene_activate_that_reached_no_device_still_answers_Accepted_as_the_controller_was_already_answered()
    {
        var sceneId = Guid.NewGuid();
        var (link, _, responses) = SceneLink(sceneId,
            new SceneActivationResult(0, [Skip(SkippedSceneActionReason.DeviceOffline), Skip(SkippedSceneActionReason.DeviceTimeout)]));

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsScene(link.Instance),
            new MatterBridgeSceneActivate("corr-outcome", sceneId.ToString(), FabricIndex: 3));

        responses.Should().ContainSingle().Which.Should().Match<MatterBridgeCommandResponse>(r => r.Success && r.Status == "Accepted");
    }

    [Fact]
    public async Task Inbound_scene_activate_the_bridge_identity_may_not_access_answers_Rejected()
    {
        var sceneId = Guid.NewGuid();
        var (link, sceneService, responses) = SceneLink(sceneId, new SceneActivationResult(1, []));
        sceneService.ActivateSceneAsync(BridgeIdentityId, sceneId, Arg.Any<CancellationToken>())
            .Returns<Task<SceneActivationResult>>(_ => throw new Reeve.Application.Scenes.SceneAccessDeniedException(sceneId));

        await link.InvokeMessageAsync(MatterBridgeTopics.CommandsScene(link.Instance),
            new MatterBridgeSceneActivate("corr-denied", sceneId.ToString(), FabricIndex: 3));

        responses.Should().ContainSingle().Which.Should().Match<MatterBridgeCommandResponse>(r => !r.Success && r.ErrorCode == "Rejected");
    }

    private static SkippedSceneAction Skip(SkippedSceneActionReason reason) =>
        new(Guid.NewGuid(), "light.isOn", reason, null);

    private static (MatterBridgeIntegrationHost.RunningLink Link, Reeve.Application.Scenes.ISceneService Scenes, List<MatterBridgeCommandResponse> Responses)
        SceneLink(Guid exportedSceneId, SceneActivationResult outcome)
    {
        var sceneService = Substitute.For<Reeve.Application.Scenes.ISceneService>();
        sceneService.ActivateSceneAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(outcome);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, [new SceneSummary(exportedSceneId, "Movie Night")]);
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), scenes, false,
            cameraScopeFactory: SceneScopeFactory(sceneService),
            liveStateReader: new EmptyLiveStateReader { ExposedScenes = { exportedSceneId } });
        var responses = new List<MatterBridgeCommandResponse>();
        link.SetPublishObserverForTest((_, payload) =>
        {
            if (payload is MatterBridgeCommandResponse r) responses.Add(r);
        });
        return (link, sceneService, responses);
    }

    private static IServiceScopeFactory SceneScopeFactory(Reeve.Application.Scenes.ISceneService sceneService)
    {
        var clock = Substitute.For<ISystemClock>();
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(Reeve.Application.Scenes.ISceneService)).Returns(sceneService);
        provider.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(clock));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(scope);
        return scopes;
    }

    [Fact]
    public async Task State_feed_projects_to_a_typed_state_message_with_a_monotonic_sequence_number()
    {
        var deviceId = Guid.NewGuid();
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false);

        var capturedAt = DateTimeOffset.UnixEpoch.AddSeconds(42);
        var snapshot = new TypedDeviceSnapshot(deviceId, "src", DeviceType.Light.ToString(), Online: true,
            new Dictionary<string, JsonElement>(), capturedAt);

        var canonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
        };
        var first = link.BuildStateMessage(LiveStateOf(snapshot, canonicalState));
        var second = link.BuildStateMessage(LiveStateOf(snapshot, canonicalState));

        first.LogicalDeviceId.Should().Be(deviceId.ToString());
        first.CanonicalState.Should().ContainKey("light.isOn");
        first.CanonicalState["light.isOn"]!.Toggle.Should().BeTrue();
        first.Timestamp.Should().Be(capturedAt.ToString("O"));
        first.Availability.Should().Be("Online");

        second.SequenceNumber.Should().BeGreaterThan(first.SequenceNumber);
    }

    [Fact]
    public async Task State_frame_is_published_only_for_an_exposed_visible_device()
    {
        var exposedLight = SummaryFor("Living Room Light", DeviceType.Light);
        var unexposedLight = SummaryFor("Pantry Light", DeviceType.Light);

        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Of(exposedLight, unexposedLight));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?>
            {
                [exposedLight.Id] = Exposed(true),
                [unexposedLight.Id] = Exposed(false),
            }));
        read.DeviceMetadata.Returns(metadata);

        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false);

        var published = new List<string>();
        link.SetPublishObserverForTest((topic, _) => published.Add(topic));
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);

        await link.PushStateForTestAsync(StateSnapshot(exposedLight.Id), NoCanonicalState, CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(unexposedLight.Id), NoCanonicalState, CancellationToken.None);

        var stateTopic = MatterBridgeCommandKinds.State;
        published.Should().ContainSingle().Which.Should().Be(stateTopic);
    }

    [Fact]
    public async Task State_frame_for_a_device_not_visible_to_the_bridge_identity_is_not_published()
    {
        var invisibleDeviceId = Guid.NewGuid();

        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of());
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, JsonDocument?>());
        read.DeviceMetadata.Returns(metadata);

        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false);

        var published = new List<string>();
        link.SetPublishObserverForTest((topic, _) => published.Add(topic));
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);

        await link.PushStateForTestAsync(StateSnapshot(invisibleDeviceId), NoCanonicalState, CancellationToken.None);

        published.Should().BeEmpty();
    }

    [Fact]
    public async Task Button_event_is_published_only_for_an_exposed_visible_scene_controller()
    {
        var exposedController = SummaryFor("Hallway Remote", DeviceType.SceneController);
        var unexposedController = SummaryFor("Garage Remote", DeviceType.SceneController);

        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>())
            .Returns(MatterBridgeFacadeRecords.Of(exposedController, unexposedController));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?>
            {
                [exposedController.Id] = Exposed(true),
                [unexposedController.Id] = Exposed(false),
            }));
        read.DeviceMetadata.Returns(metadata);

        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false);

        var published = new List<(string Topic, MatterBridgeStateMessage Message)>();
        link.SetPublishObserverForTest((topic, payload) =>
        {
            if (payload is MatterBridgeStateMessage m) published.Add((topic, m));
        });
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);

        await link.PushEventForTestAsync(ButtonEvent(exposedController.Id, buttonIndex: 2), CancellationToken.None);
        await link.PushEventForTestAsync(ButtonEvent(unexposedController.Id, buttonIndex: 2), CancellationToken.None);

        published.Should().ContainSingle();
        var (topic, message) = published[0];
        topic.Should().Be(MatterBridgeCommandKinds.State);
        message.LogicalDeviceId.Should().Be(exposedController.Id.ToString());
        message.CanonicalState.Should().ContainKey("scenecontroller.button");
        message.CanonicalState["scenecontroller.button"]!.Number.Should().Be(2);
    }

    [Fact]
    public async Task Un_exposing_a_device_stops_its_state_from_being_published_after_the_gate_refreshes()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);

        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of(light));

        var metadata = new MutableMetadataStore();
        metadata.Set(light.Id, exposed: true);
        read.DeviceMetadata.Returns(metadata);

        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false);

        var published = new List<string>();
        link.SetPublishObserverForTest((topic, _) => published.Add(topic));

        await link.RefreshExposureGateForTestAsync(CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        published.Should().ContainSingle();

        published.Clear();
        metadata.Set(light.Id, exposed: false);
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        published.Should().BeEmpty();
    }

    [Fact]
    public async Task Snapshot_revision_bumps_when_the_exposed_set_changes()
    {
        var lightA = SummaryFor("Light A", DeviceType.Light);
        var lightB = SummaryFor("Light B", DeviceType.Light);

        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(
            _ => MatterBridgeFacadeRecords.Of(lightA),
            _ => MatterBridgeFacadeRecords.Of(lightA, lightB));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?>
            {
                [lightA.Id] = Exposed(true),
                [lightB.Id] = Exposed(true),
            }));
        read.DeviceMetadata.Returns(metadata);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false);

        var earlier = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);
        var later = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);

        later.Revision.Should().BeGreaterThan(earlier.Revision);
        earlier.Devices.Should().ContainSingle(d => d.LogicalDeviceId == lightA.Id.ToString());
        later.Devices.Should().Contain(d => d.LogicalDeviceId == lightA.Id.ToString());
        later.Devices.Should().Contain(d => d.LogicalDeviceId == lightB.Id.ToString());
    }

    [Fact]
    public async Task Snapshot_sequence_is_taken_before_the_set_is_read_so_it_orders_against_live_frames()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        MatterBridgeIntegrationHost.RunningLink? link = null;
        long? stampedDuringBuild = null;
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            stampedDuringBuild = link!.BuildStateMessage(State(light.Id, light.Id, 1, true)).SequenceNumber;
            return MatterBridgeFacadeRecords.Of(light);
        });
        link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), exposeCoordinators: false,
            generations: PublishedLight(light));
        var before = link.BuildStateMessage(State(light.Id, light.Id, 1, true)).SequenceNumber;

        var snapshot = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);
        var after = link.BuildStateMessage(State(light.Id, light.Id, 2, true)).SequenceNumber;

        snapshot.SequenceNumber.Should().BeGreaterThan(before);
        stampedDuringBuild.Should().BeGreaterThan(snapshot.SequenceNumber!.Value);
        after.Should().BeGreaterThan(stampedDuringBuild!.Value);
    }

    [Fact]
    public async Task Snapshot_keeps_the_endpoint_shape_of_a_device_with_no_online_source()
    {
        var lamp = SummaryFor("Desk Lamp", DeviceType.Light) with { Availability = "Offline", CanonicalState = null, AvailabilityDescriptor = null };
        var lastKnown = new CapabilityAvailabilityDescriptor(DeviceType.Light,
            [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, Label: "On")]);
        var reader = new MutableLiveStateReader();
        var linkQuality = new UnmappedPropertyResponse("linkquality", "Link quality", "Number", 120d, null, null, null, true, null, null);
        reader.SnapshotContents[lamp.Id] = new MatterBridgeSnapshotContent("Offline", null, lastKnown, [linkQuality]);
        var link = BuildLink(ExposedLightRead(lamp, out _), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), exposeCoordinators: false, liveStateReader: reader);

        var snapshot = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);

        var device = snapshot.Devices.Should().ContainSingle(d => d.LogicalDeviceId == lamp.Id.ToString()).Subject;
        device.Availability.Should().Be("Offline");
        device.AvailabilityDescriptor.Capabilities.Should().NotBeEmpty();
        device.UnmappedProperties.Should().ContainSingle(p => p.Key == "linkquality");
        device.CanonicalState.Should().BeNull();
    }

    [Fact]
    public async Task Snapshot_carries_availability_and_state_read_from_the_primary_not_the_visible_device_read()
    {
        var lamp = SummaryFor("Desk Lamp", DeviceType.Light) with
        {
            Availability = "Online",
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: true) },
        };
        var other = SummaryFor("Other", DeviceType.Light);
        var primary = new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: false) };
        var reader = new MutableLiveStateReader();
        reader.SnapshotContents[lamp.Id] = new MatterBridgeSnapshotContent("Offline", primary, lamp.AvailabilityDescriptor);
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of(lamp, other));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?> { [lamp.Id] = Exposed(true), [other.Id] = Exposed(true) }));
        read.DeviceMetadata.Returns(metadata);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false, liveStateReader: reader);

        var snapshot = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);

        var device = snapshot.Devices.Single(d => d.LogicalDeviceId == lamp.Id.ToString());
        device.Availability.Should().Be("Offline");
        device.CanonicalState!["light.isOn"]!.Toggle.Should().BeFalse();
        snapshot.Devices.Single(d => d.LogicalDeviceId == other.Id.ToString()).Availability.Should().Be("Online");
    }

    [Fact]
    public async Task Snapshot_carries_the_area_labels_read_from_the_primary_and_drops_them_once_cleared()
    {
        var robot = SummaryFor("Robot", DeviceType.Vacuum);
        var other = SummaryFor("Other", DeviceType.Light);
        var reader = new MutableLiveStateReader();
        reader.SnapshotContents[robot.Id] = new MatterBridgeSnapshotContent(
            "Online", null, robot.AvailabilityDescriptor, null, new Dictionary<string, string> { ["Kuchnia"] = "Kitchen" });
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of(robot, other));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?> { [robot.Id] = Exposed(true), [other.Id] = Exposed(true) }));
        read.DeviceMetadata.Returns(metadata);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false, liveStateReader: reader);

        var labelled = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);
        reader.SnapshotContents[robot.Id] = reader.SnapshotContents[robot.Id] with { AreaLabels = new Dictionary<string, string> { ["Kuchnia"] = "Cooking room" } };
        var renamed = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);
        reader.SnapshotContents[robot.Id] = reader.SnapshotContents[robot.Id] with { AreaLabels = new Dictionary<string, string>() };
        var cleared = await link.BuildAndStampSnapshotForTestAsync(CancellationToken.None);

        labelled.Devices.Single(d => d.LogicalDeviceId == robot.Id.ToString()).AreaLabels.Should().Equal(new Dictionary<string, string> { ["Kuchnia"] = "Kitchen" });
        renamed.Devices.Single(d => d.LogicalDeviceId == robot.Id.ToString()).AreaLabels.Should().Equal(new Dictionary<string, string> { ["Kuchnia"] = "Cooking room" });
        cleared.Devices.Single(d => d.LogicalDeviceId == robot.Id.ToString()).AreaLabels.Should().BeNull("a cleared label leaves nothing for the bridge to show");
        labelled.Devices.Single(d => d.LogicalDeviceId == other.Id.ToString()).AreaLabels.Should().BeNull();
    }

    [Fact]
    public async Task Un_exposing_via_a_direct_metadata_write_stops_state_and_button_publishing_after_resync()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var controller = SummaryFor("Hallway Remote", DeviceType.SceneController);

        var store = new MutableMetadataStore();
        store.Set(light.Id, exposed: true);
        store.Set(controller.Id, exposed: true);

        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of(light, controller));
        read.DeviceMetadata.Returns(store);

        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false);

        var published = new List<string>();
        link.SetPublishObserverForTest((topic, _) => published.Add(topic));

        var stateTopic = MatterBridgeCommandKinds.State;

        await link.RebuildOnceAsync(CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        await link.PushEventForTestAsync(ButtonEvent(controller.Id, buttonIndex: 1), CancellationToken.None);
        published.Where(t => t == stateTopic).Should().HaveCount(2, "both exposed devices publish while exposed");

        published.Clear();
        store.Set(light.Id, exposed: false);
        store.Set(controller.Id, exposed: false);

        await link.RebuildOnceAsync(CancellationToken.None);

        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        await link.PushEventForTestAsync(ButtonEvent(controller.Id, buttonIndex: 1), CancellationToken.None);

        published.Where(t => t == stateTopic).Should().BeEmpty("un-exposed via a non-Matter surface ⇒ no live frames after resync");

        published.Clear();
        store.Set(light.Id, exposed: true);
        await link.RebuildOnceAsync(CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        published.Where(t => t == stateTopic).Should().ContainSingle("a re-exposed device resumes publishing");
    }
    [Fact]
    public async Task A_device_unexposed_and_exposed_again_continues_above_its_last_sequence_number()
    {
        var flip = SummaryFor("Flip Light", DeviceType.Light);
        var kept = SummaryFor("Kept Light", DeviceType.Light);
        var store = new MutableMetadataStore();
        store.Set(flip.Id, exposed: true);
        store.Set(kept.Id, exposed: true);
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of(flip, kept));
        read.DeviceMetadata.Returns(store);
        var link = BuildLinkFor(read);
        var published = RecordStateMessages(link);
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(flip.Id), NoCanonicalState, CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(flip.Id, online: false), NoCanonicalState, CancellationToken.None);
        var lastBefore = published.Last().SequenceNumber;

        store.Set(flip.Id, exposed: false);
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);
        store.Set(flip.Id, exposed: true);
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);

        published.Clear();
        await link.PushStateForTestAsync(StateSnapshot(flip.Id), NoCanonicalState, CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(kept.Id), NoCanonicalState, CancellationToken.None);
        published.Should().HaveCount(2);
        published[0].SequenceNumber.Should().BeGreaterThan(lastBefore, "a counter that restarted would make the bridge drop the frame");
        published[1].SequenceNumber.Should().BeGreaterThan(published[0].SequenceNumber);
    }

    [Fact]
    public async Task A_new_link_numbers_its_frames_above_the_last_frame_of_the_previous_link()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch.AddDays(20000));
        var oldLink = BuildLinkFor(ExposedLightRead(light, out _), clock: clock);
        var oldFrames = RecordStateMessages(oldLink);
        await oldLink.RefreshExposureGateForTestAsync(CancellationToken.None);
        await oldLink.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        await oldLink.PushStateForTestAsync(StateSnapshot(light.Id, online: false), NoCanonicalState, CancellationToken.None);

        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch.AddDays(20000).AddMilliseconds(5));
        var newLink = BuildLinkFor(ExposedLightRead(light, out _), clock: clock);
        var newFrames = RecordStateMessages(newLink);
        await newLink.RefreshExposureGateForTestAsync(CancellationToken.None);
        await newLink.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);

        newFrames.Should().ContainSingle().Which.SequenceNumber.Should().BeGreaterThan(oldFrames.Last().SequenceNumber);
        newFrames[0].SequenceNumber.Should().BeLessThan(1L << 53, "the bridge reads the number as a JS double");
    }

    private static MatterBridgeLiveState LiveStateOf(
        TypedDeviceSnapshot snapshot,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState) =>
        new(snapshot.LogicalDeviceId, snapshot.LogicalDeviceId, 1, snapshot.Online, snapshot.CapturedAtUtc, canonicalState);

    [Fact]
    public void A_new_link_catches_up_when_its_clock_starts_behind_the_old_link()
    {
        var clock = Substitute.For<ISystemClock>();
        var start = DateTimeOffset.UnixEpoch.AddDays(20000);
        clock.UtcNow.Returns(start);
        var oldLink = BuildLinkFor(Substitute.For<IDeviceReadAccess>(), clock: clock);
        var snapshot = StateSnapshot(Guid.NewGuid());
        var oldFrames = Enumerable.Range(0, 3)
            .Select(_ => oldLink.BuildStateMessage(LiveStateOf(snapshot, NoCanonicalState)))
            .ToArray();

        clock.UtcNow.Returns(start.AddMilliseconds(-2));
        var newLink = BuildLinkFor(Substitute.For<IDeviceReadAccess>(), clock: clock);
        clock.UtcNow.Returns(start.AddMilliseconds(10));
        var newFrames = Enumerable.Range(0, 2)
            .Select(_ => newLink.BuildStateMessage(LiveStateOf(snapshot, NoCanonicalState)))
            .ToArray();

        newFrames[0].SequenceNumber.Should().BeGreaterThan(oldFrames[^1].SequenceNumber);
        newFrames[1].SequenceNumber.Should().BeGreaterThan(newFrames[0].SequenceNumber);
    }
    [Fact]
    public async Task A_device_the_bridge_identity_can_no_longer_see_stops_publishing_once_the_gate_rebuilds()
    {
        var light = SummaryFor("Living Room Light", DeviceType.Light);

        var store = new MutableMetadataStore();
        store.Set(light.Id, exposed: true);

        var visible = true;
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>())
            .Returns(_ => visible ? MatterBridgeFacadeRecords.Of(light) : MatterBridgeFacadeRecords.Of());
        read.DeviceMetadata.Returns(store);

        var link = BuildLinkFor(read);
        var published = RecordStateMessages(link);

        await link.RefreshExposureGateForTestAsync(CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        published.Should().ContainSingle();

        visible = false;
        published.Clear();
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);

        published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_change_for_an_exposed_device_sends_one_frame_and_reads_no_device()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var read = ExposedLightRead(light, out var metadata);
        var link = BuildLinkFor(read);
        var sent = RecordStateMessages(link);
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);

        read.ClearReceivedCalls();
        metadata.ClearReceivedCalls();
        var reported = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
            ["light.brightness"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 40),
        };
        await link.PushStateForTestAsync(StateSnapshot(light.Id), reported, CancellationToken.None);

        var frame = sent.Should().ContainSingle().Subject;
        frame.CanonicalState.Should().BeEquivalentTo(reported);
        frame.Availability.Should().Be("Online");
        read.ReceivedCalls().Should().BeEmpty("a live frame is built from the report, not from a device read");
        metadata.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_report_that_changes_nothing_the_bridge_holds_sends_no_frame_and_burns_no_sequence_number()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var link = BuildLinkFor(ExposedLightRead(light, out _));
        var sent = RecordStateMessages(link);
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);

        static Dictionary<string, CanonicalCapabilityStateValue?> Report(bool on, params string[] modes) => new()
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: on),
            ["light.modes"] = new CanonicalCapabilityStateValue(CapabilityKind.TokenSet) { Tokens = modes },
        };

        await link.PushStateForTestAsync(StateSnapshot(light.Id), Report(true, "a", "b"), CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), Report(true, "a", "b"), CancellationToken.None);
        sent.Should().ContainSingle();

        await link.PushStateForTestAsync(StateSnapshot(light.Id), Report(false, "a", "b"), CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), Report(false, "a"), CancellationToken.None);

        sent.Select(m => m.SequenceNumber).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems().And.HaveCount(3);
    }

    [Fact]
    public async Task An_availability_flip_with_unchanged_values_still_sends()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var link = BuildLinkFor(ExposedLightRead(light, out _));
        var sent = RecordStateMessages(link);
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);

        var values = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
        };
        await link.PushStateForTestAsync(StateSnapshot(light.Id), values, CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id, online: false), values, CancellationToken.None);

        sent.Select(m => m.Availability).Should().Equal("Online", "Offline");
    }

    [Fact]
    public async Task A_rebuilt_gate_makes_the_next_unchanged_report_send_again()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var link = BuildLinkFor(ExposedLightRead(light, out _));
        var sent = RecordStateMessages(link);
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);

        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        sent.Should().ContainSingle();

        await link.RefreshExposureGateForTestAsync(CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_frame_the_session_did_not_deliver_is_sent_again_when_the_report_repeats()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var channel = new FlakySessionChannel();
        var link = BuildLinkFor(ExposedLightRead(light, out _), channel);
        link.SetPublishObserverForTest((_, _) => { });
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);

        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);

        channel.Attempts.Should().Equal(false, true);
    }

    [Fact]
    public async Task Open_window_awaits_the_next_open_state_with_a_fresh_QR_and_returns_it()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false);
        var requests = new List<MatterBridgeCommissioningRequest>();
        link.SetPublishObserverForTest((_, payload) =>
        {
            if (payload is MatterBridgeCommissioningRequest r) requests.Add(r);
        });

        var fresh = new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            WindowKind: "enhanced", QrCodePayload: "MT:FRESH", ManualPairingCode: "1234-567-8901",
            WindowExpiresAtUtc: "2026-01-01T00:10:00Z");

        var openTask = link.OpenCommissioningWindowAsync(CancellationToken.None);
        await WaitUntilAsync(() => requests.Any(r => r.Action == "open-window"));
        link.PushCommissioningStateForTest(fresh);

        var result = await openTask;
        result.Should().BeSameAs(fresh);
        result!.QrCodePayload.Should().Be("MT:FRESH");
        requests.Should().ContainSingle(r => r.Action == "open-window" && r.FabricIndex == null);
    }

    [Fact]
    public async Task Repeated_control_plane_projections_are_persisted_once_per_link_and_changes_are_persisted()
    {
        var settings = Substitute.For<IIntegrationSettingsStore>();
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, cameraScopeFactory: SettingsScopeFactory(settings));
        var state = new MatterBridgeCommissioningState(false, true, 1, 2, "enhanced", "qr", "manual", "expiry");
        var list = new MatterBridgeFabricList([new MatterBridgeFabricDescriptor(1, 2, "node", "Home")]);

        await link.IngestDataForTestAsync(MatterBridgeDataKinds.Commissioning, state);
        await link.IngestDataForTestAsync(MatterBridgeDataKinds.Commissioning, state with { });
        await link.IngestDataForTestAsync(MatterBridgeDataKinds.FabricList, list);
        await link.IngestDataForTestAsync(MatterBridgeDataKinds.FabricList,
            new MatterBridgeFabricList([new MatterBridgeFabricDescriptor(1, 2, "node", "Home")]));
        await link.IngestDataForTestAsync(MatterBridgeDataKinds.FabricList,
            new MatterBridgeFabricList([new MatterBridgeFabricDescriptor(1, 2, "node", "Renamed")]));

        await settings.Received(1).SaveValueAsync(MatterBridgeWellKnownIds.SettingsKey,
            MatterBridgeWellKnownIds.CommissioningProjectionKey, state, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await settings.Received(2).SaveValueAsync(MatterBridgeWellKnownIds.SettingsKey,
            MatterBridgeWellKnownIds.FabricListProjectionKey, Arg.Any<MatterBridgeFabricList>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Failed_projection_write_is_retried_and_reverting_state_is_persisted()
    {
        var settings = Substitute.For<IIntegrationSettingsStore>();
        var attempts = 0;
        settings.SaveValueAsync(
                MatterBridgeWellKnownIds.SettingsKey,
                MatterBridgeWellKnownIds.CommissioningProjectionKey,
                Arg.Any<MatterBridgeCommissioningState>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++attempts == 1 ? Task.FromException(new InvalidOperationException("temporary")) : Task.CompletedTask);
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), false, cameraScopeFactory: SettingsScopeFactory(settings));
        var stateA = new MatterBridgeCommissioningState(false, true, 1, 2, "enhanced", "a", "manual", "expiry");
        var stateB = stateA with { QrCodePayload = "b" };

        await link.IngestDataForTestAsync(MatterBridgeDataKinds.Commissioning, stateA);
        await link.IngestDataForTestAsync(MatterBridgeDataKinds.Commissioning, stateA);
        await link.IngestDataForTestAsync(MatterBridgeDataKinds.Commissioning, stateB);
        await link.IngestDataForTestAsync(MatterBridgeDataKinds.Commissioning, stateA);

        attempts.Should().Be(4);
    }
    [Fact]
    public async Task Open_window_ignores_a_pre_request_closed_state_and_only_resolves_on_the_open_one()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false);
        link.SetPublishObserverForTest((_, _) => { });

        var openTask = link.OpenCommissioningWindowAsync(CancellationToken.None);
        await Task.Yield();

        link.PushCommissioningStateForTest(new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: false, VendorId: 0xFFF1, ProductId: 0x8001));
        openTask.IsCompleted.Should().BeFalse("a closed state must not satisfy the open-window predicate");

        var open = new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            QrCodePayload: "MT:OPEN", ManualPairingCode: "1111-222-3333", WindowExpiresAtUtc: "2026-01-01T00:10:00Z");
        link.PushCommissioningStateForTest(open);

        (await openTask)!.QrCodePayload.Should().Be("MT:OPEN");
    }

    [Fact]
    public async Task Rotate_awaits_a_state_whose_code_DIFFERS_from_the_pre_rotate_code()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false);
        link.SetPublishObserverForTest((_, _) => { });

        link.PushCommissioningStateForTest(new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            QrCodePayload: "MT:OLD", ManualPairingCode: "0000-000-0000", WindowExpiresAtUtc: "2026-01-01T00:10:00Z"));

        var rotateTask = link.RotatePairingCodeAsync(CancellationToken.None);
        await Task.Yield();

        link.PushCommissioningStateForTest(new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            QrCodePayload: "MT:OLD", ManualPairingCode: "0000-000-0000", WindowExpiresAtUtc: "2026-01-01T00:10:00Z"));
        rotateTask.IsCompleted.Should().BeFalse("the pre-rotate code must not satisfy the rotate predicate");

        var rotated = new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            QrCodePayload: "MT:NEW", ManualPairingCode: "9999-888-7777", WindowExpiresAtUtc: "2026-01-01T00:20:00Z");
        link.PushCommissioningStateForTest(rotated);

        (await rotateTask)!.QrCodePayload.Should().Be("MT:NEW");
    }

    [Fact]
    public async Task Remove_fabric_resolves_only_on_a_fabric_list_without_that_index()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((_, _) => sent.TrySetResult());
        link.SetCommissioningReplyTimeoutForTest(5000);

        var removal = link.RemoveFabricAsync(3, CancellationToken.None);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        link.PushFabricListForTest(new MatterBridgeFabricList(
            [new MatterBridgeFabricDescriptor(3, 0x1349, "node-3", "Apple Home")]));
        removal.IsCompleted.Should().BeFalse("a list that still holds the fabric confirms nothing");

        link.PushFabricListForTest(new MatterBridgeFabricList(
        [
            new MatterBridgeFabricDescriptor(7, 0x1349, "node-7", "Google Home"),
            new MatterBridgeFabricDescriptor(3, 0x1349, "node-3", "Apple Home"),
        ]));
        removal.IsCompleted.Should().BeFalse("only this index leaving confirms this request");

        link.PushFabricListForTest(new MatterBridgeFabricList(
            [new MatterBridgeFabricDescriptor(7, 0x1349, "node-7", "Google Home")]));
        await removal.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_fabric_list_that_still_holds_the_index_never_satisfies_the_remove()
    {
        var time = new TimerLog();
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false, time: time);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((_, _) => sent.TrySetResult());
        link.SetCommissioningReplyTimeoutForTest(500);

        var removal = link.RemoveFabricAsync(3, CancellationToken.None);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        link.PushFabricListForTest(new MatterBridgeFabricList(
            [new MatterBridgeFabricDescriptor(3, 0x1349, "node-3", "Apple Home")]));
        await time.TimerWithDue(TimeSpan.FromMilliseconds(500)).WaitAsync(TimeSpan.FromSeconds(30));
        time.Advance(TimeSpan.FromMilliseconds(500));

        await FluentActions.Awaiting(() => removal.WaitAsync(TimeSpan.FromSeconds(5)))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>()
            .WithMessage("*remove-fabric*");
    }

    [Fact]
    public async Task Open_window_times_out_as_unconfirmed_rather_than_answering_the_stale_projection()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false);
        link.SetPublishObserverForTest((_, _) => { });
        link.SetCommissioningReplyTimeoutForTest(50);
        link.PushCommissioningStateForTest(new MatterBridgeCommissioningState(
            Commissioned: true, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            QrCodePayload: "MT:LAST-KNOWN", ManualPairingCode: "0000-000-0000"));

        await FluentActions.Awaiting(() => link.OpenCommissioningWindowAsync(CancellationToken.None))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>()
            .WithMessage("*open-window*");
    }

    [Fact]
    public async Task Rotate_times_out_as_unconfirmed()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false);
        link.SetPublishObserverForTest((_, _) => { });
        link.SetCommissioningReplyTimeoutForTest(50);

        await FluentActions.Awaiting(() => link.RotatePairingCodeAsync(CancellationToken.None))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>()
            .WithMessage("*rotate*");
    }

    [Fact]
    public async Task Remove_fabric_times_out_as_unconfirmed()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false);
        link.SetPublishObserverForTest((_, _) => { });
        link.SetCommissioningReplyTimeoutForTest(50);

        await FluentActions.Awaiting(() => link.RemoveFabricAsync(3, CancellationToken.None))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>()
            .WithMessage("*remove-fabric*");
    }

    [Fact]
    public async Task A_send_the_channel_refuses_throws_at_once_instead_of_waiting_out_the_budget()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false,
            channel: new RefusingSessionChannel());
        link.SetPublishObserverForTest((_, _) => { });
        link.SetCommissioningReplyTimeoutForTest(5000);

        await FluentActions.Awaiting(() => link.RemoveFabricAsync(3, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no live session*");
        await FluentActions.Awaiting(() => link.OpenCommissioningWindowAsync(CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no live session*");
    }

    [Fact]
    public async Task A_link_torn_down_during_the_wait_reports_the_command_as_unconfirmed()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.SetPublishObserverForTest((_, _) => sent.TrySetResult());
        link.SetCommissioningReplyTimeoutForTest(5000);

        var removal = link.RemoveFabricAsync(3, CancellationToken.None);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await link.DisposeAsync();

        await FluentActions.Awaiting(() => removal.WaitAsync(TimeSpan.FromSeconds(5)))
            .Should().ThrowAsync<MatterBridgeCommandUnconfirmedException>();
    }


    [Fact]
    public async Task Open_window_on_a_disconnected_link_throws_so_the_service_maps_a_clear_400()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false);

        var act = () => link.OpenCommissioningWindowAsync(CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    private sealed class TimerCountingTimeProvider : FakeTimeProvider
    {
        private int timersCreated;

        public int TimersCreated => Volatile.Read(ref timersCreated);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref timersCreated);
            return timer;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        try { await Spin.UntilAsync(condition, TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { }
        condition().Should().BeTrue("the awaited condition should hold within the timeout");
    }

    private static Task BoundedAsync(Task task) => task.WaitAsync(TimeSpan.FromSeconds(5));

    private static Task BoundedAsync(ValueTask task) => task.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    private static Task<T> BoundedAsync<T>(ValueTask<T> task) => task.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task A_frame_sent_while_a_snapshot_is_in_flight_is_resent_after_the_snapshot()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var link = BuildLinkFor(ExposedLightRead(light, out _));
        var stateFrames = 0;
        var injected = false;
        var on = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
        };
        link.SetPublishObserverForTest((kind, _) =>
        {
            if (kind == MatterBridgeCommandKinds.State) stateFrames++;
            if (kind == MatterBridgeCommandKinds.ExposeSnapshot && !injected)
            {
                injected = true;
                link.PushStateForTestAsync(StateSnapshot(light.Id), on, CancellationToken.None).GetAwaiter().GetResult();
            }
        });

        await link.RebuildOnceAsync(CancellationToken.None);
        stateFrames.Should().Be(1);

        await link.PushStateForTestAsync(StateSnapshot(light.Id), on, CancellationToken.None);
        stateFrames.Should().Be(2, "the snapshot overwrote the bridge with older state, so the repeat is not redundant");
    }

    [Fact]
    public async Task A_bridge_session_opening_makes_the_next_unchanged_report_send_again()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var link = BuildLinkFor(ExposedLightRead(light, out _));
        var sent = RecordStateMessages(link);
        await using var host = BuildHostFor(link, new ManualAccessChangeSource());
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);

        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        sent.Should().ContainSingle();

        host.OnBridgeSessionOpened();
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        sent.Should().HaveCount(2);
    }
    [Fact]
    public async Task A_revocation_whose_hint_was_lost_stops_pushes_within_the_periodic_interval()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var time = new TimerCountingTimeProvider();
        var interval = TimeSpan.FromSeconds(25);
        var visible = true;
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(_ =>
            visible ? MatterBridgeFacadeRecords.Of(light) : MatterBridgeFacadeRecords.Of());
        var store = new MutableMetadataStore();
        store.Set(light.Id, exposed: true);
        read.DeviceMetadata.Returns(store);

        var link = BuildLinkFor(read, time: time, periodicInterval: interval);
        var recorder = FrameRecorder.Attach(link);
        await link.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => recorder.Snapshots >= 1);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        recorder.States.Should().ContainSingle();

        visible = false;
        recorder.States.Clear();
        await WaitUntilAsync(() => time.TimersCreated >= 1);
        time.Advance(interval);
        await WaitUntilAsync(() => recorder.Snapshots >= 2);
        await link.PushStateForTestAsync(StateSnapshot(light.Id, online: false), NoCanonicalState, CancellationToken.None);
        recorder.States.Should().BeEmpty();
        await link.DisposeAsync();
    }

    private static TypedDeviceSnapshot StateSnapshot(Guid deviceId, bool online = true) => new(
        deviceId, "src", DeviceType.Light.ToString(), Online: online,
        new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch);

    private static DeviceEventSnapshot ButtonEvent(Guid deviceId, int buttonIndex) => new(
        deviceId,
        DeviceEventTypeTokens.ButtonSingleClick,
        new DeviceEventPayload(ButtonIndex: buttonIndex),
        DateTimeOffset.UnixEpoch);

    private static TypedDeviceDetailResponse SceneControllerDetail(Guid id) => new(
        Id: id,
        SourceId: "src",
        FriendlyName: "Remote",
        DeviceType: DeviceType.SceneController.ToString(),
        Availability: "Online",
        RoomId: null,
        RoomName: null,
        CategoryId: null,
        CategoryKey: null,
        CategoryName: null,
        CapturedAtUtc: DateTimeOffset.UnixEpoch,
        LastSeenAtUtc: DateTimeOffset.UnixEpoch,
        Freshness: "Fresh",
        State: null,
        IsControllable: true,
        Capabilities: [],
        EffectiveAccess: new EffectiveDeviceAccessResponse(id, true, true, "Role", null, false, true),
        UnmappedProperties: [],
        RecentCommands: [],
        AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(DeviceType.SceneController, []),
        CanonicalState: new Dictionary<string, CanonicalCapabilityStateValue?>());

    private static TypedDeviceDetailResponse DetailWith(Guid id, IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState) => new(
        Id: id,
        SourceId: "src",
        FriendlyName: "Device",
        DeviceType: DeviceType.Light.ToString(),
        Availability: "Online",
        RoomId: null,
        RoomName: null,
        CategoryId: null,
        CategoryKey: null,
        CategoryName: null,
        CapturedAtUtc: DateTimeOffset.UnixEpoch,
        LastSeenAtUtc: DateTimeOffset.UnixEpoch,
        Freshness: "Fresh",
        State: null,
        IsControllable: true,
        Capabilities: [],
        EffectiveAccess: new EffectiveDeviceAccessResponse(id, true, true, "Role", null, false, true),
        UnmappedProperties: [],
        RecentCommands: [],
        AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(DeviceType.Light, []),
        CanonicalState: canonicalState);


    [Fact]
    public async Task A_snapshot_request_for_an_unparseable_device_id_answers_with_a_failure_not_silence()
    {
        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), exposeCoordinators: false);
        var sent = new List<(string CommandKind, object? Payload)>();
        link.SetPublishObserverForTest((commandKind, payload) => sent.Add((commandKind, payload)));

        await link.IngestDataAsync(MatterBridgeSessionFrames.CreateSnapshotRequestData(
            new MatterBridgeSnapshotRequest("corr-1", "not-a-guid", 1)));

        var send = sent.Should().ContainSingle(x => x.CommandKind == MatterBridgeCommandKinds.SnapshotResponse).Subject;
        var response = send.Payload.Should().BeOfType<MatterBridgeSnapshotResponse>().Subject;
        response.CorrelationId.Should().Be("corr-1");
        response.Success.Should().BeFalse();
        response.DataBase64.Should().BeNull();
    }

    [Fact]
    public async Task A_camera_with_no_snapshot_route_answers_NoSnapshot_rather_than_an_empty_frame()
    {
        var deviceId = Guid.NewGuid();
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(BridgeIdentityId, deviceId, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(Guid.NewGuid(), "cam-1", DeviceType.Camera));
        var origins = Substitute.For<ICameraMediaOriginResolver>();
        origins.ResolveAsync(Arg.Any<Guid>(), "cam-1", Arg.Any<CancellationToken>())
            .Returns(new CameraMediaOrigin(new Uri("http://192.0.2.10:1984"), SnapshotPath: null, MseStreamPath: "/api/stream.mp4"));

        var response = await CaptureThroughLink(deviceId, access, origins, new StubJpegHandler([]));

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be("NoSnapshot");
    }

    [Fact]
    public async Task A_camera_snapshot_comes_back_as_the_frames_bytes_in_Base64()
    {
        var deviceId = Guid.NewGuid();
        var frame = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(BridgeIdentityId, deviceId, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(Guid.NewGuid(), "cam-1", DeviceType.Camera));
        var origins = Substitute.For<ICameraMediaOriginResolver>();
        origins.ResolveAsync(Arg.Any<Guid>(), "cam-1", Arg.Any<CancellationToken>())
            .Returns(new CameraMediaOrigin(new Uri("http://192.0.2.10:1984"), SnapshotPath: "/api/frame.jpeg", MseStreamPath: null));

        var response = await CaptureThroughLink(deviceId, access, origins, new StubJpegHandler(frame));

        response.Success.Should().BeTrue();
        response.DataBase64.Should().Be(Convert.ToBase64String(frame));
        response.ErrorCode.Should().BeNull();
    }

    [Fact]
    public async Task A_camera_whose_privacy_withholds_its_still_answers_Privacy_without_asking_the_camera()
    {
        var deviceId = Guid.NewGuid();
        var access = Substitute.For<ICameraMediaAccess>();
        access.ResolveAsync(BridgeIdentityId, deviceId, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(
                Guid.NewGuid(), "cam-1", DeviceType.Camera, CameraStillWithholding.PrivacyShutterClosed));
        var origins = Substitute.For<ICameraMediaOriginResolver>();
        origins.ResolveAsync(Arg.Any<Guid>(), "cam-1", Arg.Any<CancellationToken>())
            .Returns(new CameraMediaOrigin(new Uri("http://192.0.2.10:1984"), SnapshotPath: "/api/frame.jpeg", MseStreamPath: null));

        var response = await CaptureThroughLink(deviceId, access, origins, new StubJpegHandler([0xFF, 0xD8, 0xFF, 0xD9]));

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be("Privacy");
        response.DataBase64.Should().BeNull();
        await origins.DidNotReceiveWithAnyArgs().ResolveAsync(default, default!, default);
    }

    private static async Task<MatterBridgeSnapshotResponse> CaptureThroughLink(
        Guid deviceId, ICameraMediaAccess access, ICameraMediaOriginResolver origins, HttpMessageHandler handler)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ICameraMediaAccess)).Returns(access);
        provider.GetService(typeof(ICameraMediaOriginResolver)).Returns(origins);
        provider.GetService(typeof(CameraProxyClient))
            .Returns(new CameraProxyClient(new HttpClient(handler), NullLogger<CameraProxyClient>.Instance));
        provider.GetService(typeof(IOptions<CameraMediaOptions>)).Returns(Options.Create(new CameraMediaOptions()));
        provider.GetService(typeof(DeviceIngestViewCache)).Returns(
            IngestViewCaching.Standalone(new TestClock(DateTimeOffset.UnixEpoch)));

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var link = BuildLink(Substitute.For<IDeviceReadAccess>(), Substitute.For<IDeviceControlAccess>(),
            Substitute.For<ISceneControlAccess>(), exposeCoordinators: false, cameraScopeFactory: scopeFactory);
        var sent = new List<(string CommandKind, object? Payload)>();
        link.SetPublishObserverForTest((commandKind, payload) => sent.Add((commandKind, payload)));

        await link.IngestDataAsync(MatterBridgeSessionFrames.CreateSnapshotRequestData(
            new MatterBridgeSnapshotRequest("corr-1", deviceId.ToString(), 1)));

        var send = sent.Should().ContainSingle(x => x.CommandKind == MatterBridgeCommandKinds.SnapshotResponse).Subject;
        return send.Payload.Should().BeOfType<MatterBridgeSnapshotResponse>().Subject;
    }

    private sealed class StubJpegHandler(byte[] frame) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var message = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(frame) };
            message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            return Task.FromResult(message);
        }
    }

    private static MatterBridgeIntegrationHost.RunningLink BuildLink(
        IDeviceReadAccess read, IDeviceControlAccess control, ISceneControlAccess scenes, bool exposeCoordinators,
        IServiceScopeFactory? cameraScopeFactory = null,
        IMatterBridgeSessionChannel? channel = null,
        TimeProvider? time = null,
        TimeSpan? periodicInterval = null,
        IMatterBridgeLiveStateRelay? liveStateRelay = null,
        ISystemClock? clock = null,
        IMatterBridgeLiveStateReader? liveStateReader = null,
        bool clustered = false,
        IClusterGenerations? generations = null,
        PluginGrantTypeState? grantState = null,
        Action? ensureOwner = null,
        IMatterBridgeButtonPressRelay? pressRelay = null,
        Func<bool>? isOwner = null,
        Reeve.Application.Telemetry.DomainMetrics? metrics = null,
        bool sceneGrant = true,
        Microsoft.Extensions.Logging.ILogger<MatterBridgeIntegrationHost.RunningLink>? logger = null)
    {
        var options = new MatterBridgeOptions(
            Enabled: true,
            InstanceId: "matter-bridge-test",
            BridgeIdentityId: BridgeIdentityId,
            ExposeCoordinators: exposeCoordinators);
        liveStateReader ??= new EmptyLiveStateReader();
        var derived = generations is null ? new DerivedMatterGenerations(BridgeIdentityId, options, read, scenes, () => (liveStateReader as EmptyLiveStateReader)?.ExposedScenes ?? []) : null;
        var hostServices = new FakeHostServices(derived?.Read ?? read, control, sceneGrant ? scenes : null);

        if (clock is null)
        {
            clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        }
        var scopeFactory = cameraScopeFactory ?? IngestViewCaching.SinkScopeFactory(clock);

        var eventFeed = new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);
        var eventSink = new InfrastructureDeviceEventSink(
            MatterBridgeWellKnownIds.MatterBridge,
            scopeFactory,
            IngestViewCaching.Standalone(clock),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            eventFeed,
            clock,
            NullLogger<InfrastructureDeviceEventSink>.Instance);

        var sessionChannel = channel ?? new RecordingSessionChannel();

        return new MatterBridgeIntegrationHost.RunningLink(
            options, hostServices, scopeFactory, clock, eventSink, eventFeed,
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            liveStateRelay ?? new LocalMatterBridgeLiveStateRelay(),
            pressRelay ?? new LocalMatterBridgeButtonPressRelay(),
            liveStateReader,
            generations ?? derived!,
            MatterGenerationRig.Scopes(), clustered,
            ensureOwner ?? (() => { }),
            isOwner ?? (() => true),
            metrics ?? new PressMetricsProbe().Metrics,
            _ => Task.CompletedTask,
            sessionChannel, logger ?? NullLogger<MatterBridgeIntegrationHost.RunningLink>.Instance)
        {
            TimeProvider = time ?? TimeProvider.System,
            PeriodicRebuildInterval = periodicInterval ?? TimeSpan.FromSeconds(25),
            GrantState = grantState ?? PluginGrantTypeState.None,
        };
    }

    private static IServiceScopeFactory SettingsScopeFactory(IIntegrationSettingsStore settings)
    {
        var clock = Substitute.For<ISystemClock>();
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(IIntegrationSettingsStore)).Returns(settings);
        provider.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(clock));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(scope);
        return scopes;
    }

    private sealed class RecordingLiveStateRelay : IMatterBridgeLiveStateRelay
    {
        private Func<MatterBridgeLiveState, CancellationToken, Task>? handler;
        private Func<CancellationToken, Task>? reconcile;
        public int SubscriberCount => handler is null ? 0 : 1;
        public ValueTask<bool> TryPublishAsync(MatterBridgeLiveState state, CancellationToken ct = default) => ValueTask.FromResult(false);
        public IDisposable Subscribe(Func<MatterBridgeLiveState, CancellationToken, Task> callback, Func<CancellationToken, Task>? onReconcile = null)
        {
            handler = callback;
            reconcile = onReconcile;
            return new Unsubscriber(this, callback);
        }
        public Task RaiseAsync(MatterBridgeLiveState state) => handler?.Invoke(state, CancellationToken.None) ?? Task.CompletedTask;
        public Task RaiseReconcileAsync() => reconcile?.Invoke(CancellationToken.None) ?? Task.CompletedTask;
        private sealed class Unsubscriber(RecordingLiveStateRelay owner, Func<MatterBridgeLiveState, CancellationToken, Task> callback) : IDisposable
        {
            public void Dispose() { if (owner.handler == callback) { owner.handler = null; owner.reconcile = null; } }
        }
    }

    private sealed class EmptyLiveStateReader : IMatterBridgeLiveStateReader
    {
        public HashSet<Guid> ExposedScenes { get; } = [];
        public Task<IReadOnlyDictionary<Guid, MatterBridgeLiveStateProbe>> ProbeAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, MatterBridgeLiveStateProbe>>(new Dictionary<Guid, MatterBridgeLiveStateProbe>());
        public Task<IReadOnlyDictionary<Guid, MatterBridgeLiveState>> ReadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, MatterBridgeLiveState>>(new Dictionary<Guid, MatterBridgeLiveState>());
        public Task<IReadOnlyDictionary<Guid, MatterBridgeSnapshotContent>> ReadSnapshotContentAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, MatterBridgeSnapshotContent>>(new Dictionary<Guid, MatterBridgeSnapshotContent>());
    }

    private sealed class MutableLiveStateReader : IMatterBridgeLiveStateReader
    {
        private int probeCount;
        private int readCount;
        private int readCompletedCount;
        public int ProbeCount => Volatile.Read(ref probeCount);
        public int ReadCount => Volatile.Read(ref readCount);
        public int ReadCompletedCount => Volatile.Read(ref readCompletedCount);
        public ConcurrentDictionary<Guid, MatterBridgeLiveStateProbe> Probes { get; } = new();
        public ConcurrentDictionary<Guid, MatterBridgeLiveState> States { get; } = new();
        public ConcurrentDictionary<Guid, MatterBridgeSnapshotContent> SnapshotContents { get; } = new();
        public Action? OnRead { get; set; }
        public Task<IReadOnlyDictionary<Guid, MatterBridgeSnapshotContent>> ReadSnapshotContentAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, MatterBridgeSnapshotContent>>(SnapshotContents.Where(pair => ids.Contains(pair.Key)).ToDictionary());
        public Task<IReadOnlyDictionary<Guid, MatterBridgeLiveStateProbe>> ProbeAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            Interlocked.Increment(ref probeCount);
            return Task.FromResult<IReadOnlyDictionary<Guid, MatterBridgeLiveStateProbe>>(Probes.Where(pair => ids.Contains(pair.Key)).ToDictionary());
        }
        public Task<IReadOnlyDictionary<Guid, MatterBridgeLiveState>> ReadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            OnRead?.Invoke();
            Interlocked.Increment(ref readCount);
            IReadOnlyDictionary<Guid, MatterBridgeLiveState> result = States.Where(pair => ids.Contains(pair.Key)).ToDictionary();
            Interlocked.Increment(ref readCompletedCount);
            return Task.FromResult(result);
        }
    }

    private sealed class SignalingTimeProvider : TimeProvider
    {
        private readonly FakeTimeProvider inner;
        private readonly object gate = new();
        private readonly List<ParkedTimer> parked = new();
        private int timersCreated;
        public int TimersCreated => Volatile.Read(ref timersCreated);
        public TaskCompletionSource TimerRegistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SignalingTimeProvider(DateTimeOffset start) => inner = new FakeTimeProvider(start);
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override long GetTimestamp() => inner.GetTimestamp();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ParkedTimer(this, inner.CreateTimer(callback, state, dueTime, period), dueTime);
            lock (gate) parked.Add(timer);
            Interlocked.Increment(ref timersCreated);
            TimerRegistered.TrySetResult();
            return timer;
        }
        public void Advance(TimeSpan amount) => inner.Advance(amount);

        private bool IsParkedOn(TimeSpan due)
        {
            lock (gate) return parked.Exists(timer => timer.Due == due);
        }

        public async Task AdvanceUntilHealPassCountAsync(MatterBridgeIntegrationHost.RunningLink link, int count, TimeSpan interval)
        {
            await Spin.UntilAsync(() => link.CompletedHealPassCount >= count || IsParkedOn(interval), TimeSpan.FromSeconds(30));
            while (link.CompletedHealPassCount < count)
            {
                var timers = TimersCreated;
                Advance(interval);
                await Spin.UntilAsync(() => link.CompletedHealPassCount >= count || TimersCreated > timers, TimeSpan.FromSeconds(30));
            }
            link.CompletedHealPassCount.Should().BeGreaterThanOrEqualTo(count);
        }

        private sealed class ParkedTimer(SignalingTimeProvider owner, ITimer timer, TimeSpan due) : ITimer
        {
            public TimeSpan Due { get; } = due;
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public void Dispose()
            {
                lock (owner.gate) owner.parked.Remove(this);
                timer.Dispose();
            }
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RecordingSessionChannel : IMatterBridgeSessionChannel
    {
        public readonly List<Reeve.Adapters.Protocol.Session.SessionEnvelope> Sent = new();
        public Guid SessionId { get; set; } = Guid.NewGuid();
        public volatile bool Accept = true;
        public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<Guid?>(SessionId);
        public ValueTask<bool> SendCommandAsync(Reeve.Adapters.Protocol.Session.SessionEnvelope command, CancellationToken cancellationToken = default)
        {
            Sent.Add(command);
            return ValueTask.FromResult(Accept);
        }
    }

    private sealed class BlockingFirstStateSessionChannel : IMatterBridgeSessionChannel
    {
        private int stateSendCount;
        public TaskCompletionSource FirstStateSendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstState { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StateSendCount => Volatile.Read(ref stateSendCount);
        public ConcurrentQueue<MatterBridgeStateMessage> AcceptedStates { get; } = new();
        public Guid SessionId { get; set; } = Guid.NewGuid();
        public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<Guid?>(SessionId);
        public async ValueTask<bool> SendCommandAsync(Reeve.Adapters.Protocol.Session.SessionEnvelope command, CancellationToken cancellationToken = default)
        {
            var state = MatterBridgeSessionFrames.TryReadState(command);
            if (!state.IsSuccess) return true;
            if (Interlocked.Increment(ref stateSendCount) == 1)
            {
                FirstStateSendStarted.TrySetResult();
                await ReleaseFirstState.Task.WaitAsync(cancellationToken);
            }
            AcceptedStates.Enqueue(state.Payload!);
            return true;
        }
    }

    private sealed class FirstStateSendUnavailableChannel : IMatterBridgeSessionChannel
    {
        private int stateAttemptCount;
        public TaskCompletionSource FirstStateAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StateAttemptCount => Volatile.Read(ref stateAttemptCount);
        public ConcurrentQueue<MatterBridgeStateMessage> AcceptedStates { get; } = new();
        public Guid SessionId { get; set; } = Guid.NewGuid();
        public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<Guid?>(SessionId);
        public async ValueTask<bool> SendCommandAsync(Reeve.Adapters.Protocol.Session.SessionEnvelope command, CancellationToken cancellationToken = default)
        {
            var state = MatterBridgeSessionFrames.TryReadState(command);
            if (!state.IsSuccess) return true;
            if (Interlocked.Increment(ref stateAttemptCount) == 1)
            {
                FirstStateAttempt.TrySetResult();
                await ReleaseFirstAttempt.Task.WaitAsync(cancellationToken);
                return false;
            }
            AcceptedStates.Enqueue(state.Payload!);
            return true;
        }
    }

    private sealed class OfflineSessionChannel : IMatterBridgeSessionChannel
    {
        public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<Guid?>(null);
        public ValueTask<bool> SendCommandAsync(Reeve.Adapters.Protocol.Session.SessionEnvelope command, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(false);
    }

    private sealed class RefusingSessionChannel : IMatterBridgeSessionChannel
    {
        public Guid SessionId { get; set; } = Guid.NewGuid();
        public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<Guid?>(SessionId);
        public ValueTask<bool> SendCommandAsync(Reeve.Adapters.Protocol.Session.SessionEnvelope command, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(false);
    }

    private static void ConfigureSceneList(ISceneControlAccess scenes, IReadOnlyCollection<SceneSummary> entries)
    {
        scenes
            .WithSceneServiceAsync(Arg.Any<Func<ISceneService, CancellationToken, Task<IReadOnlyCollection<Reeve.Contracts.Scenes.SceneSummary>>>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyCollection<Reeve.Contracts.Scenes.SceneSummary>>(
                entries.Select(e => new Reeve.Contracts.Scenes.SceneSummary
                {
                    Id = e.Id,
                    Name = e.Name,
                    IsEnabled = e.Enabled,
                    ActionCount = 1,
                    CreatedAtUtc = DateTimeOffset.UnixEpoch,
                    UpdatedAtUtc = DateTimeOffset.UnixEpoch,
                    Description = null,
                    LastActivatedAtUtc = null,
                    ModelFindingCount = 0,
                    ModelWarningCount = 0,
                    MissingDeviceActionCount = 0,
                }).ToList()));
    }

    private static TypedDeviceSummaryResponse SummaryFor(string name, DeviceType type) => new(
        Id: Guid.NewGuid(),
        SourceId: "src:" + Guid.NewGuid().ToString("N"),
        FriendlyName: name,
        DeviceType: type.ToString(),
        Availability: "Online",
        RoomId: null,
        RoomName: null,
        CategoryId: null,
        CategoryKey: null,
        CategoryName: null,
        CapturedAtUtc: DateTimeOffset.UnixEpoch,
        LastSeenAtUtc: DateTimeOffset.UnixEpoch,
        Freshness: "Fresh",
        IsControllable: true,
        EffectiveAccess: new EffectiveDeviceAccessResponse(Guid.Empty, true, true, "Role", null, false, true),
        UnmappedProperties: [],
        Capabilities: null,
        AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(type, []),
        CanonicalState: null);

    private static JsonDocument Exposed(bool value) =>
        JsonDocument.Parse($$"""{ "isExposed": {{(value ? "true" : "false")}} }""");

    private static readonly IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> NoCanonicalState =
        new Dictionary<string, CanonicalCapabilityStateValue?>();

    private static IDeviceReadAccess ExposedLightRead(TypedDeviceSummaryResponse light, out IPluginDeviceMetadata metadata)
    {
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of(light));
        var store = Substitute.For<IPluginDeviceMetadata>();
        store.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?> { [light.Id] = Exposed(true) }));
        read.DeviceMetadata.Returns(store);
        metadata = store;
        return read;
    }

    private static MatterBridgeIntegrationHost.RunningLink BuildLinkFor(
        IDeviceReadAccess read,
        IMatterBridgeSessionChannel? channel = null,
        TimeProvider? time = null,
        TimeSpan? periodicInterval = null,
        ISystemClock? clock = null)
    {
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        return BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false, channel: channel,
            time: time, periodicInterval: periodicInterval, clock: clock);
    }

    private static MatterBridgeIntegrationHost BuildHostFor(
        MatterBridgeIntegrationHost.RunningLink link, IDeviceAccessChangeSource access,
        MatterBridgeStateSignal? signal = null, IClusterGenerations? generations = null, bool owner = false)
    {
        var linkGate = Substitute.For<IMatterBridgeLinkGate>();
        linkGate.IsOwner.Returns(owner);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var host = new MatterBridgeIntegrationHost(
            Substitute.For<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            Substitute.For<IPluginDeviceOwnershipIndex>(),
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            clock,
            linkGate,
            Substitute.For<IMatterBridgeSessionChannel>(),
            Substitute.For<IMatterBridgeInboundFrameRelay>(),
            new LocalMatterBridgeLiveStateRelay(),
            new LocalMatterBridgeButtonPressRelay(),
            Substitute.For<IMatterBridgeLiveStateReader>(), Substitute.For<Reeve.Infrastructure.Cluster.IOwnershipCoordinationMode>(),
            access,
            generations ?? Substitute.For<IClusterGenerations>(),
            MatterGenerationRig.Scopes(),
            signal ?? new MatterBridgeStateSignal(),
            new PressMetricsProbe().Metrics,
            NullLogger<MatterBridgeIntegrationHost>.Instance);
        host.AttachLinkForTest(link);
        return host;
    }

    private sealed class ManualAccessChangeSource : IDeviceAccessChangeSource
    {
        private Action? handler;
        public void Raise() => handler?.Invoke();
        public IDisposable Subscribe(Action onChanged)
        {
            handler = onChanged;
            return new NoopDisposable();
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private static List<MatterBridgeStateMessage> RecordStateMessages(MatterBridgeIntegrationHost.RunningLink link)
    {
        var sent = new List<MatterBridgeStateMessage>();
        link.SetPublishObserverForTest((_, payload) =>
        {
            if (payload is MatterBridgeStateMessage m) sent.Add(m);
        });
        return sent;
    }

    private sealed class FrameRecorder
    {
        private int snapshots;
        public List<MatterBridgeStateMessage> States { get; } = new();
        public int Snapshots => Volatile.Read(ref snapshots);

        public static FrameRecorder Attach(MatterBridgeIntegrationHost.RunningLink link)
        {
            var recorder = new FrameRecorder();
            link.SetPublishObserverForTest((kind, payload) =>
            {
                if (payload is MatterBridgeStateMessage state) recorder.States.Add(state);
                if (kind == MatterBridgeCommandKinds.ExposeSnapshot) Interlocked.Increment(ref recorder.snapshots);
            });
            return recorder;
        }
    }

    private sealed class FlakySessionChannel : IMatterBridgeSessionChannel
    {
        public readonly List<bool> Attempts = new();
        public Guid SessionId { get; set; } = Guid.NewGuid();
        public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<Guid?>(SessionId);
        public ValueTask<bool> SendCommandAsync(Reeve.Adapters.Protocol.Session.SessionEnvelope command, CancellationToken cancellationToken = default)
        {
            var delivered = Attempts.Count > 0;
            Attempts.Add(delivered);
            return ValueTask.FromResult(delivered);
        }
    }

    private sealed record SceneSummary(Guid Id, string Name, bool Enabled = true);

    private sealed class MutableMetadataStore : IPluginDeviceMetadata
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, JsonDocument?> _store = new();

        public void Set(Guid id, bool exposed) =>
            _store[id] = JsonDocument.Parse($$"""{ "isExposed": {{(exposed ? "true" : "false")}} }""");

        public Task<JsonDocument?> GetAsync(Guid logicalDeviceId, CancellationToken ct) =>
            Task.FromResult(_store.TryGetValue(logicalDeviceId, out var doc) ? doc : null);

        public Task SetAsync(Guid logicalDeviceId, JsonDocument? metadata, CancellationToken ct)
        {
            _store[logicalDeviceId] = metadata;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid logicalDeviceId, CancellationToken ct)
        {
            _store.TryRemove(logicalDeviceId, out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<Guid, JsonDocument?>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
                _store.ToDictionary(entry => entry.Key, entry => Clone(entry.Value)));

        private static JsonDocument? Clone(JsonDocument? document) =>
            document is null ? null : JsonDocument.Parse(document.RootElement.GetRawText());
    }

    private sealed class FakeHostServices(IDeviceReadAccess read, IDeviceControlAccess control, ISceneControlAccess? scenes)
        : IPluginHostServices
    {
        public IPluginAuditSink AuditSink => Substitute.For<IPluginAuditSink>();
        public IDeviceEventSink DeviceEvents => Substitute.For<IDeviceEventSink>();
        public Microsoft.Extensions.Caching.Memory.IMemoryCache Cache =>
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        public Microsoft.Extensions.Logging.ILogger Logger => NullLogger.Instance;
        public Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry IssueRegistry => Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>();
        public IPluginDataProtector DataProtector => Substitute.For<IPluginDataProtector>();
        public string ReplicaId => "test-replica";
        public IReadOnlyCollection<string> GrantedPermissions => [PluginPermissions.DevicesRead, PluginPermissions.DevicesControl, PluginPermissions.ScenesControl, PluginPermissions.Settings];
        public PluginDeviceTypeScope GrantedDeviceTypes => PluginDeviceTypeScope.AllTypes;

        public T? TryGet<T>() where T : class
        {
            if (typeof(T) == typeof(IDeviceReadAccess)) return (T)read;
            if (typeof(T) == typeof(IDeviceControlAccess)) return (T)control;
            if (typeof(T) == typeof(ISceneControlAccess)) return (T?)scenes;
            return null;
        }
    }
}

internal static class MatterBridgeRunningLinkTestExtensions
{
    internal static async Task<IReadOnlyList<MatterBridgeExposeDevice>> BuildExposeSetAsync(
        this MatterBridgeIntegrationHost.RunningLink link, CancellationToken ct) =>
        (await link.BuildAndStampSnapshotForTestAsync(ct)).Devices;

    internal static Task PushStateForTestAsync(
        this MatterBridgeIntegrationHost.RunningLink link,
        TypedDeviceSnapshot snapshot,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
        CancellationToken ct) =>
        link.PushStateForTestAsync(snapshot, canonicalState,
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(snapshot.LogicalDeviceId, 1), ct);
}

internal static class RunningLinkTestExtensions
{
    public static async Task InvokeMessageAsync<T>(this MatterBridgeIntegrationHost.RunningLink link, string topic, T payload)
    {
        _ = topic;
        var dataKind = payload switch
        {
            MatterBridgeCanonicalCommand => MatterBridgeDataKinds.CanonicalCommand,
            MatterBridgeSceneActivate => MatterBridgeDataKinds.SceneActivate,
            MatterBridgeCommissioningState => MatterBridgeDataKinds.Commissioning,
            MatterBridgeFabricList => MatterBridgeDataKinds.FabricList,
            MatterBridgeFabricEvent => MatterBridgeDataKinds.FabricEvent,
            _ => throw new InvalidOperationException($"No bridge → backend DATA mapping for payload type {typeof(T).Name}."),
        };
        await link.IngestDataForTestAsync(dataKind, payload);
    }
}
