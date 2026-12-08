using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed partial class MatterBridgeIntegrationHostTests
{
    private static readonly Guid PeerOrigin = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid OtherPeerOrigin = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset PressTime = DateTimeOffset.UnixEpoch.AddSeconds(100);

    private sealed class PressRig(
        MatterBridgeIntegrationHost.RunningLink link, TypedDeviceSummaryResponse controller, PressMetricsProbe metrics, FakeTimeProvider time,
        List<MatterBridgeStateMessage> frames, MutableMetadataStore store)
    {
        public MutableMetadataStore Store { get; } = store;
        public MatterBridgeIntegrationHost.RunningLink Link { get; } = link;
        public Guid Id { get; } = controller.Id;
        public PressMetricsProbe Metrics { get; } = metrics;
        public FakeTimeProvider Time { get; } = time;
        public List<MatterBridgeStateMessage> Frames { get; } = frames;

        public Task Local(DeviceEventSnapshot press) => Link.PushEventForTestAsync(press, CancellationToken.None);

        public Task Forwarded(DeviceEventSnapshot press, Guid origin) => Link.PushForwardedPressForTestAsync(
            new MatterBridgeButtonPress(
                press.LogicalDeviceId, press.Payload.ButtonIndex!.Value, press.OccurredAtUtc.AddMilliseconds(7), FireDedupKey.ForEventFire(press), origin),
            CancellationToken.None);

        public int[] Buttons => [.. Frames.Select(frame => (int)frame.CanonicalState["scenecontroller.button"]!.Number!.Value)];
    }

    private static async Task<PressRig> PressRigAsync(
        bool clustered = true, Func<bool>? isOwner = null, bool exposed = true, IMatterBridgeSessionChannel? channel = null)
    {
        var controller = SummaryFor("Hallway Remote", DeviceType.SceneController);
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(MatterBridgeFacadeRecords.Of(controller));
        var store = new MutableMetadataStore();
        store.Set(controller.Id, exposed);
        read.DeviceMetadata.Returns(store);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var probe = new PressMetricsProbe();
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false,
            channel: channel, time: time, clustered: clustered, isOwner: isOwner, metrics: probe.Metrics);
        var frames = new List<MatterBridgeStateMessage>();
        link.SetPublishObserverForTest((_, payload) =>
        {
            if (payload is MatterBridgeStateMessage message) lock (frames) frames.Add(message);
        });
        await link.RefreshExposureGateForTestAsync(CancellationToken.None);
        return new PressRig(link, controller, probe, time, frames, store);
    }

    private static DeviceEventSnapshot OccurrencePress(Guid id, int button, int second) =>
        ButtonEvent(id, button) with { ObservedAtUtc = PressTime.AddSeconds(second) };

    [Fact]
    public async Task A_forwarded_press_is_sent_to_the_bridge_as_one_button_frame()
    {
        var rig = await PressRigAsync();

        await rig.Forwarded(OccurrencePress(rig.Id, 4, 0), PeerOrigin);

        rig.Buttons.Should().Equal(4);
        rig.Metrics.Count("delivered").Should().Be(1);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task One_press_arriving_locally_and_forwarded_is_delivered_once_in_either_order(bool localFirst, bool occurrenceNamed)
    {
        var rig = await PressRigAsync();
        var press = occurrenceNamed ? OccurrencePress(rig.Id, 2, 0) : ButtonEvent(rig.Id, 2);

        if (localFirst)
        {
            await rig.Local(press);
            await rig.Forwarded(press, PeerOrigin);
        }
        else
        {
            await rig.Forwarded(press, PeerOrigin);
            await rig.Local(press);
        }

        rig.Buttons.Should().Equal(2);
        rig.Metrics.Count("deduplicated").Should().Be(1);
    }

    [Fact]
    public async Task Two_presses_with_different_observed_times_are_two_frames_whichever_way_they_arrive()
    {
        var rig = await PressRigAsync();

        await rig.Local(OccurrencePress(rig.Id, 2, 0));
        await rig.Forwarded(OccurrencePress(rig.Id, 2, 1), PeerOrigin);
        await rig.Local(OccurrencePress(rig.Id, 2, 2));

        rig.Buttons.Should().Equal(2, 2, 2);
    }

    [Fact]
    public async Task Two_identical_payload_named_presses_from_one_origin_are_two_frames_and_the_peers_copies_are_dropped()
    {
        var rig = await PressRigAsync();
        var press = ButtonEvent(rig.Id, 5);

        await rig.Local(press);
        await rig.Forwarded(press, PeerOrigin);
        await rig.Local(press);
        await rig.Forwarded(press, PeerOrigin);

        rig.Buttons.Should().Equal(5, 5);
    }

    [Fact]
    public async Task A_payload_named_press_from_another_origin_is_delivered_after_the_dedup_window()
    {
        var rig = await PressRigAsync();
        var press = ButtonEvent(rig.Id, 5);
        await rig.Forwarded(press, PeerOrigin);

        await rig.Forwarded(press, OtherPeerOrigin);
        rig.Buttons.Should().Equal(5);
        rig.Time.Advance(TimeSpan.FromSeconds(11));
        await rig.Forwarded(press, OtherPeerOrigin);

        rig.Buttons.Should().Equal(5, 5);
    }

    [Fact]
    public async Task A_copy_rejected_by_the_exposure_gate_does_not_consume_the_key()
    {
        var rig = await PressRigAsync(exposed: false);
        var press = OccurrencePress(rig.Id, 3, 0);
        await rig.Forwarded(press, PeerOrigin);
        rig.Buttons.Should().BeEmpty();

        rig.Store.Set(rig.Id, exposed: true);
        await rig.Link.RefreshExposureGateForTestAsync(CancellationToken.None);
        await rig.Local(press);

        rig.Buttons.Should().Equal(3);
    }

    [Fact]
    public async Task A_press_is_dropped_without_consuming_its_key_while_this_replica_does_not_hold_the_tenure()
    {
        var owner = false;
        var rig = await PressRigAsync(isOwner: () => owner);
        var press = OccurrencePress(rig.Id, 3, 0);

        await rig.Local(press);
        await rig.Forwarded(press, PeerOrigin);
        rig.Buttons.Should().BeEmpty();
        owner = true;
        await rig.Forwarded(press, PeerOrigin);

        rig.Buttons.Should().Equal(3);
    }

    [Fact]
    public async Task A_press_after_the_link_is_disposed_sends_nothing()
    {
        var rig = await PressRigAsync();
        await rig.Link.DisposeAsync();

        await rig.Forwarded(OccurrencePress(rig.Id, 1, 0), PeerOrigin);
        await rig.Local(OccurrencePress(rig.Id, 1, 1));

        rig.Buttons.Should().BeEmpty();
    }

    [Fact]
    public async Task On_a_single_node_identical_payload_named_presses_and_repeated_occurrences_are_all_delivered()
    {
        var rig = await PressRigAsync(clustered: false);

        await rig.Local(ButtonEvent(rig.Id, 5));
        await rig.Local(ButtonEvent(rig.Id, 5));
        await rig.Local(OccurrencePress(rig.Id, 6, 0));
        await rig.Local(OccurrencePress(rig.Id, 6, 0));

        rig.Buttons.Should().Equal(5, 5, 6, 6);
        rig.Metrics.Count("deduplicated").Should().Be(0);
    }

    [Fact]
    public async Task A_press_the_session_refuses_is_counted_as_send_failed()
    {
        var channel = new RecordingSessionChannel { Accept = false };
        var rig = await PressRigAsync(channel: channel);

        await rig.Local(OccurrencePress(rig.Id, 1, 0));

        rig.Metrics.Count("send_failed").Should().Be(1);
        rig.Metrics.Count("delivered").Should().Be(0);
    }

    private sealed class YieldingSessionChannel : IMatterBridgeSessionChannel
    {
        public ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken ct = default) => ValueTask.FromResult<Guid?>(Guid.NewGuid());
        public async ValueTask<bool> SendCommandAsync(Reeve.Adapters.Protocol.Session.SessionEnvelope command, CancellationToken ct = default)
        {
            await Task.Yield();
            return true;
        }
    }

    [Fact]
    public async Task Press_frames_for_one_device_leave_in_the_order_of_their_sequence_numbers_when_sent_concurrently()
    {
        var rig = await PressRigAsync(channel: new YieldingSessionChannel());

        await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(() => i % 2 == 0
            ? rig.Local(OccurrencePress(rig.Id, 1, i))
            : rig.Forwarded(OccurrencePress(rig.Id, 1, i), PeerOrigin))));

        rig.Frames.Select(frame => frame.SequenceNumber).Should().HaveCount(400).And.BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }
}
