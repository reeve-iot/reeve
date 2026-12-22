using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Devices;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceEventKeyTests
{
    private static readonly Guid Device = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void Event_key_is_cluster_stable_when_only_occurred_at_differs()
    {
        var payload = new DeviceEventPayload(ButtonIndex: 2, ClickCount: 1, SceneId: null, Raw: null);
        var a = new DeviceEventSnapshot(Device, "button.singleClick", payload,
            new DateTimeOffset(2026, 6, 23, 9, 0, 0, 123, TimeSpan.Zero));
        var b = new DeviceEventSnapshot(Device, "button.singleClick", payload,
            new DateTimeOffset(2026, 6, 23, 9, 0, 0, 999, TimeSpan.Zero));
        DeviceEventKey.Of(a).Should().Be(DeviceEventKey.Of(b),
            "the key must be cluster-stable: OccurredAtUtc is a per-replica stamp and must not change the key");
        DeviceEventKey.Of(a).Should().Contain("button.singleClick");
    }

    [Fact]
    public void Event_key_is_distinct_for_two_physical_presses_of_the_same_button()
    {
        var firstPress = new DeviceEventSnapshot(Device, "button.singleClick",
            new DeviceEventPayload(ButtonIndex: 2),
            new DateTimeOffset(2026, 6, 23, 9, 0, 0, TimeSpan.Zero),
            RawPayload: "{\"action\":\"3_single\",\"last_seen\":\"2026-06-23T09:00:00Z\"}");
        var secondPress = new DeviceEventSnapshot(Device, "button.singleClick",
            new DeviceEventPayload(ButtonIndex: 2),
            new DateTimeOffset(2026, 6, 23, 9, 0, 5, TimeSpan.Zero),
            RawPayload: "{\"action\":\"3_single\",\"last_seen\":\"2026-06-23T09:00:05Z\"}");

        DeviceEventKey.Of(firstPress).Should().NotBe(DeviceEventKey.Of(secondPress),
            "two genuinely-distinct presses of the same button must produce distinct keys");
    }

    [Fact]
    public void Event_key_is_cluster_stable_for_one_broadcast_with_same_raw_payload()
    {
        var raw = "{\"action\":\"3_single\",\"last_seen\":\"2026-06-23T09:00:00Z\"}";
        var observed = new DateTimeOffset(2026, 6, 23, 9, 0, 0, TimeSpan.Zero);
        var replicaA = new DeviceEventSnapshot(Device, "button.singleClick",
            new DeviceEventPayload(ButtonIndex: 2),
            new DateTimeOffset(2026, 6, 23, 9, 0, 0, 123, TimeSpan.Zero), RawPayload: raw, ObservedAtUtc: observed);
        var replicaB = new DeviceEventSnapshot(Device, "button.singleClick",
            new DeviceEventPayload(ButtonIndex: 2),
            new DateTimeOffset(2026, 6, 23, 9, 0, 0, 999, TimeSpan.Zero), RawPayload: raw, ObservedAtUtc: observed);

        DeviceEventKey.Of(replicaA).Should().Be(DeviceEventKey.Of(replicaB),
            "one broadcast (same raw payload) must yield one cluster-stable key despite per-replica OccurredAtUtc");
    }

    [Fact]
    public void Event_key_is_distinct_for_two_presses_via_observed_at_when_no_raw_payload()
    {
        var first = new DeviceEventSnapshot(Device, "button.singleClick",
            new DeviceEventPayload(ButtonIndex: 0),
            new DateTimeOffset(2026, 6, 23, 9, 0, 0, TimeSpan.Zero),
            ObservedAtUtc: new DateTimeOffset(2026, 6, 23, 9, 0, 0, TimeSpan.Zero));
        var second = new DeviceEventSnapshot(Device, "button.singleClick",
            new DeviceEventPayload(ButtonIndex: 0),
            new DateTimeOffset(2026, 6, 23, 9, 0, 9, TimeSpan.Zero),
            ObservedAtUtc: new DateTimeOffset(2026, 6, 23, 9, 0, 9, TimeSpan.Zero));

        DeviceEventKey.Of(first).Should().NotBe(DeviceEventKey.Of(second),
            "distinct device observed-at values mark genuinely-distinct presses");
    }

    [Fact]
    public void Event_key_changes_when_event_type_differs()
    {
        var occurred = new DateTimeOffset(2026, 6, 23, 9, 0, 0, TimeSpan.Zero);
        var payload = new DeviceEventPayload(ButtonIndex: 2, ClickCount: 1, SceneId: null, Raw: null);
        var single = new DeviceEventSnapshot(Device, "button.singleClick", payload, occurred);
        var doubl = new DeviceEventSnapshot(Device, "button.doubleClick", payload, occurred);
        DeviceEventKey.Of(single).Should().NotBe(DeviceEventKey.Of(doubl));
    }

    [Fact]
    public void Event_key_changes_when_click_count_or_payload_differs()
    {
        var occurred = new DateTimeOffset(2026, 6, 23, 9, 0, 0, TimeSpan.Zero);
        var oneClick = new DeviceEventSnapshot(Device, "button.singleClick",
            new DeviceEventPayload(ButtonIndex: 2, ClickCount: 1), occurred);
        var twoClicks = new DeviceEventSnapshot(Device, "button.singleClick",
            new DeviceEventPayload(ButtonIndex: 2, ClickCount: 2), occurred);
        DeviceEventKey.Of(oneClick).Should().NotBe(DeviceEventKey.Of(twoClicks),
            "a genuinely distinct gesture must produce a distinct key");

        var rawA = new DeviceEventSnapshot(Device, "raw",
            new DeviceEventPayload(Raw: "action_a"), occurred);
        var rawB = new DeviceEventSnapshot(Device, "raw",
            new DeviceEventPayload(Raw: "action_b"), occurred);
        DeviceEventKey.Of(rawA).Should().NotBe(DeviceEventKey.Of(rawB));
    }

    [Fact]
    public void Two_detections_on_one_camera_get_two_keys_when_the_producer_supplies_an_event_id()
    {
        var deviceId = Guid.NewGuid();
        var first = CameraDetection(deviceId, eventId: "1786874002.027616-splwt1");
        var second = CameraDetection(deviceId, eventId: "1786874019.914028-qq31mo");

        DeviceEventKey.Of(first).Should().NotBe(DeviceEventKey.Of(second));
    }

    [Fact]
    public void One_detection_seen_by_two_replicas_still_gets_one_key()
    {
        var deviceId = Guid.NewGuid();
        var onReplicaA = CameraDetection(deviceId, eventId: "1786874002.027616-splwt1");
        var onReplicaB = CameraDetection(deviceId, eventId: "1786874002.027616-splwt1",
            occurredAtUtc: DateTimeOffset.UnixEpoch.AddMilliseconds(742));

        DeviceEventKey.Of(onReplicaA).Should().Be(DeviceEventKey.Of(onReplicaB));
    }

    [Fact]
    public void A_button_press_is_unaffected_because_it_carries_no_event_id()
    {
        var deviceId = Guid.NewGuid();
        var press = new DeviceEventSnapshot(
            LogicalDeviceId: deviceId,
            EventType: DeviceEventTypeTokens.ButtonSingleClick,
            Payload: new DeviceEventPayload(ButtonIndex: 0),
            OccurredAtUtc: DateTimeOffset.UnixEpoch,
            RawPayload: "{\"scene\":1,\"counter\":7}",
            ObservedAtUtc: null);
        var nextPress = press with { RawPayload = "{\"scene\":1,\"counter\":8}" };

        press.EventId.Should().BeNull("a button producer supplies none");
        DeviceEventKey.Of(press).Should().NotBe(DeviceEventKey.Of(nextPress),
            "with no event id the raw payload is still the discriminator it was before");
    }

    [Fact]
    public void An_event_id_is_folded_in_beside_the_raw_payload_not_instead_of_it()
    {
        var deviceId = Guid.NewGuid();
        var first = new DeviceEventSnapshot(
            LogicalDeviceId: deviceId,
            EventType: DeviceEventTypeTokens.ButtonSingleClick,
            Payload: new DeviceEventPayload(ButtonIndex: 0) { EventId = "0xabc-scene-controller" },
            OccurredAtUtc: DateTimeOffset.UnixEpoch,
            RawPayload: "{\"action\":\"single\",\"counter\":7}");
        var second = first with { RawPayload = "{\"action\":\"single\",\"counter\":8}" };

        DeviceEventKey.Of(first).Should().NotBe(DeviceEventKey.Of(second),
            "the raw payload still tells the two presses apart even though both carry the same event id");
    }

    [Fact]
    public void An_event_id_is_folded_in_beside_the_observed_at_not_instead_of_it()
    {
        var deviceId = Guid.NewGuid();
        var first = new DeviceEventSnapshot(
            LogicalDeviceId: deviceId,
            EventType: DeviceEventTypeTokens.ButtonSingleClick,
            Payload: new DeviceEventPayload(ButtonIndex: 0) { EventId = "0xabc-scene-controller" },
            OccurredAtUtc: DateTimeOffset.UnixEpoch,
            ObservedAtUtc: new DateTimeOffset(2026, 6, 23, 9, 0, 0, TimeSpan.Zero));
        var second = first with { ObservedAtUtc = new DateTimeOffset(2026, 6, 23, 9, 0, 9, TimeSpan.Zero) };

        DeviceEventKey.Of(first).Should().NotBe(DeviceEventKey.Of(second),
            "the device-reported observed-at still tells the two presses apart under a shared event id");
    }

    [Fact]
    public void The_event_id_is_normalised_the_way_the_history_row_normalises_it()
    {
        var deviceId = Guid.NewGuid();

        DeviceEventKey.Of(CameraDetection(deviceId, "  1786874002.027616-splwt1  "))
            .Should().Be(DeviceEventKey.Of(CameraDetection(deviceId, "1786874002.027616-splwt1")),
                "the history row and the media route both see the trimmed id, so the key must hash the trimmed id");
        DeviceEventKey.Of(CameraDetection(deviceId, "   "))
            .Should().Be(DeviceEventKey.Of(CameraDetection(deviceId, eventId: null)),
                "whitespace is not an identity");
    }

    private static DeviceEventSnapshot CameraDetection(
        Guid deviceId, string? eventId, DateTimeOffset? occurredAtUtc = null) =>
        new(
            LogicalDeviceId: deviceId,
            EventType: DeviceEventTypeTokens.CameraObjectDetected,
            Payload: new DeviceEventPayload(ObjectClass: "car", Zone: "gate", Confidence: 0.82)
            {
                EventId = eventId,
            },
            OccurredAtUtc: occurredAtUtc ?? DateTimeOffset.UnixEpoch,
            RawPayload: null,
            ObservedAtUtc: null);

    [Fact]
    public void A_press_key_is_occurrence_named_by_its_observed_at_alone()
    {
        var press = new DeviceEventSnapshot(Device, "button.singleClick", new DeviceEventPayload(ButtonIndex: 1) { EventId = "obj-1" },
            DateTimeOffset.UtcNow, RawPayload: "{\"action\":\"single\"}");

        DeviceEventKey.IsPayloadNamed(DeviceEventKey.OfPress(press)).Should().BeTrue(
            "a producer id such as a tracked-object id is shared by several events");
        var timed = press with { ObservedAtUtc = new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero) };
        DeviceEventKey.OfPress(timed).Should().Be(DeviceEventKey.Of(timed));
        DeviceEventKey.IsPayloadNamed(DeviceEventKey.OfPress(timed)).Should().BeFalse();
    }
}
