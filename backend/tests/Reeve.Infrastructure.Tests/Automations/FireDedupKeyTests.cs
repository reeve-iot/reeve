using System.Globalization;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class FireDedupKeyTests
{
    private static readonly Guid Device = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void State_key_uses_source_observed_at_when_present()
    {
        var observed = new DateTimeOffset(2026, 6, 23, 10, 0, 0, TimeSpan.Zero);
        var a = new DeviceStateSnapshot(Device, "z2m/sensor", "{\"t\":21}",
            CapturedAtUtc: new DateTimeOffset(2026, 6, 23, 10, 0, 0, 123, TimeSpan.Zero), SourceTimestampUtc: observed);
        var b = new DeviceStateSnapshot(Device, "z2m/sensor", "{\"t\":21}",
            CapturedAtUtc: new DateTimeOffset(2026, 6, 23, 10, 0, 0, 999, TimeSpan.Zero), SourceTimestampUtc: observed);

        FireDedupKey.ForState(a).Should().Be(FireDedupKey.ForState(b),
            "the key must be cluster-stable: source-observed-at, not per-replica CapturedAtUtc");
        FireDedupKey.ForState(a).Should().Contain("z2m/sensor").And.Contain("obs:");
    }

    [Fact]
    public void State_key_falls_back_to_payload_hash_when_no_source_timestamp()
    {
        var a = new DeviceStateSnapshot(Device, "ha/light", "{\"state\":\"ON\"}",
            CapturedAtUtc: DateTimeOffset.UtcNow, SourceTimestampUtc: null);
        var b = new DeviceStateSnapshot(Device, "ha/light", "{\"state\":\"ON\"}",
            CapturedAtUtc: DateTimeOffset.UtcNow.AddSeconds(5), SourceTimestampUtc: null);

        var key = FireDedupKey.ForState(a);
        key.Should().Contain("sha:").And.Contain("ha/light");
        key.Should().Be(FireDedupKey.ForState(b), "the raw payload is byte-identical across replicas");
    }

    [Fact]
    public void State_key_changes_when_payload_changes_under_hash_fallback()
    {
        var on = new DeviceStateSnapshot(Device, "ha/light", "{\"state\":\"ON\"}", DateTimeOffset.UtcNow, null);
        var off = new DeviceStateSnapshot(Device, "ha/light", "{\"state\":\"OFF\"}", DateTimeOffset.UtcNow, null);
        FireDedupKey.ForState(on).Should().NotBe(FireDedupKey.ForState(off));
    }

    [Fact]
    public void A_canonical_state_without_payload_or_observed_at_gets_the_same_payload_named_key_on_every_replica()
    {
        var values = new Dictionary<string, string?> { ["switch.channels[0].isOn"] = "true", ["sensor.power"] = "12" };
        var replicaA = new DeviceStateSnapshot(Device, "driver/plug", string.Empty, DateTimeOffset.UtcNow) { CanonicalState = values };
        var replicaB = new DeviceStateSnapshot(Device, "driver/plug", null, DateTimeOffset.UtcNow.AddSeconds(3))
        {
            CanonicalState = values.Reverse().ToDictionary(pair => pair.Key, pair => pair.Value),
        };

        var key = FireDedupKey.ForState(replicaA);

        key.Should().NotBeNullOrEmpty().And.Be(FireDedupKey.ForState(replicaB));
        FireDedupKey.IsPayloadNamed(key).Should().BeTrue("two identical reports share these values, so they name a payload");
    }

    [Fact]
    public void A_canonical_state_key_differs_when_a_value_or_the_source_differs()
    {
        DeviceStateSnapshot Snap(string source, string? value) =>
            new(Device, source, null, DateTimeOffset.UtcNow) { CanonicalState = new Dictionary<string, string?> { ["k"] = value } };

        var keys = new[] { Snap("a", "1"), Snap("a", "2"), Snap("a", ""), Snap("a", null), Snap("b", "1") }
            .Select(FireDedupKey.ForState).ToList();

        keys.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_key_the_previous_release_already_built_is_unchanged_so_a_mixed_fleet_claims_one_key()
    {
        var observed = new DeviceStateSnapshot(Device, "z2m/sensor", "{\"t\":21}", DateTimeOffset.UtcNow,
            new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
        var raw = new DeviceStateSnapshot(Device, "ha/light", "{\"state\":\"ON\"}", DateTimeOffset.UtcNow);
        var canonical = new Dictionary<string, string?> { ["switch.channels[0].isOn"] = "true" };

        FireDedupKey.ForState(observed).Should().Be("state:z2m/sensor|obs:2026-11-04T12:00:00.0000000Z");
        FireDedupKey.ForState(raw).Should().Be("payload:state:ha/light|sha:3B4899A127D1840F5D8B2A99B33B46F2632E7C56ECC8B3A85C90CEF3B85A4BF9");
        FireDedupKey.ForState(observed with { CanonicalState = canonical }).Should().Be(FireDedupKey.ForState(observed));
        FireDedupKey.ForState(raw with { CanonicalState = canonical }).Should().Be(FireDedupKey.ForState(raw),
            "canonical values are read only when there is no observed-at and no raw payload");
    }

    [Fact]
    public void A_state_with_no_observed_at_payload_or_canonical_values_is_refused()
    {
        var empty = new DeviceStateSnapshot(Device, "x", null, DateTimeOffset.UtcNow, null)
        {
            CanonicalState = new Dictionary<string, string?>(),
        };

        var act = () => FireDedupKey.ForState(empty);

        act.Should().Throw<InvalidOperationException>().WithMessage("*no cluster-stable fire key*");
    }

    [Fact]
    public void Event_key_is_cluster_stable_when_only_occurred_at_differs()
    {
        var payload = new DeviceEventPayload(ButtonIndex: 2, ClickCount: 1, SceneId: null, Raw: null);
        var a = new DeviceEventSnapshot(Device, "button.singleClick", payload,
            new DateTimeOffset(2026, 6, 23, 9, 0, 0, 123, TimeSpan.Zero));
        var b = new DeviceEventSnapshot(Device, "button.singleClick", payload,
            new DateTimeOffset(2026, 6, 23, 9, 0, 0, 999, TimeSpan.Zero));
        FireDedupKey.ForEvent(a).Should().Be(FireDedupKey.ForEvent(b),
            "the key must be cluster-stable: OccurredAtUtc is a per-replica stamp and must not change the key");
        FireDedupKey.ForEvent(a).Should().Contain("button.singleClick");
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

        FireDedupKey.ForEvent(firstPress).Should().NotBe(FireDedupKey.ForEvent(secondPress),
            "two genuinely-distinct presses of the same button must produce distinct fire keys");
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

        FireDedupKey.ForEvent(replicaA).Should().Be(FireDedupKey.ForEvent(replicaB),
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

        FireDedupKey.ForEvent(first).Should().NotBe(FireDedupKey.ForEvent(second),
            "distinct device observed-at values mark genuinely-distinct presses");
    }

    [Fact]
    public void Event_key_changes_when_event_type_differs()
    {
        var occurred = new DateTimeOffset(2026, 6, 23, 9, 0, 0, TimeSpan.Zero);
        var payload = new DeviceEventPayload(ButtonIndex: 2, ClickCount: 1, SceneId: null, Raw: null);
        var single = new DeviceEventSnapshot(Device, "button.singleClick", payload, occurred);
        var doubl = new DeviceEventSnapshot(Device, "button.doubleClick", payload, occurred);
        FireDedupKey.ForEvent(single).Should().NotBe(FireDedupKey.ForEvent(doubl));
    }

    [Fact]
    public void Event_key_changes_when_click_count_or_payload_differs()
    {
        var occurred = new DateTimeOffset(2026, 6, 23, 9, 0, 0, TimeSpan.Zero);
        var oneClick = new DeviceEventSnapshot(Device, "button.singleClick",
            new DeviceEventPayload(ButtonIndex: 2, ClickCount: 1), occurred);
        var twoClicks = new DeviceEventSnapshot(Device, "button.singleClick",
            new DeviceEventPayload(ButtonIndex: 2, ClickCount: 2), occurred);
        FireDedupKey.ForEvent(oneClick).Should().NotBe(FireDedupKey.ForEvent(twoClicks),
            "a genuinely distinct gesture must produce a distinct key");

        var rawA = new DeviceEventSnapshot(Device, "raw",
            new DeviceEventPayload(Raw: "action_a"), occurred);
        var rawB = new DeviceEventSnapshot(Device, "raw",
            new DeviceEventPayload(Raw: "action_b"), occurred);
        FireDedupKey.ForEvent(rawA).Should().NotBe(FireDedupKey.ForEvent(rawB));
    }

    [Fact]
    public void Location_key_is_cluster_stable_over_recorded_at_and_user()
    {
        var recorded = new DateTimeOffset(2026, 6, 23, 8, 0, 0, TimeSpan.Zero);
        var user = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var a = new UserLocationSnapshot(user, 50.0, 19.0, recorded, DeviceKind.Phone, "phone", []);
        var b = new UserLocationSnapshot(user, 50.0, 19.0, recorded, DeviceKind.Phone, "phone", []);
        FireDedupKey.ForLocation(a, GeofenceEventType.Enter)
            .Should().Be(FireDedupKey.ForLocation(b, GeofenceEventType.Enter));
        FireDedupKey.ForLocation(a, GeofenceEventType.Enter)
            .Should().NotBe(FireDedupKey.ForLocation(a, GeofenceEventType.Leave));
    }

    [Fact]
    public void Location_key_carries_no_cleartext_pii()
    {
        var recorded = new DateTimeOffset(2026, 6, 23, 8, 0, 0, TimeSpan.Zero);
        var user = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var lat = 50.061389;
        var lon = 19.937222;
        var snap = new UserLocationSnapshot(user, lat, lon, recorded, DeviceKind.Phone, "phone", []);

        var key = FireDedupKey.ForLocation(snap, GeofenceEventType.Enter);

        key.Should().StartWith("geo:", "a non-sensitive namespace prefix is kept");
        key.Should().NotContain(user.ToString("N"), "the user id must not leak into the Redis key");
        key.Should().NotContain(user.ToString(), "the user id must not leak into the Redis key");
        key.Should().NotContain(lat.ToString("R", CultureInfo.InvariantCulture),
            "exact latitude must not leak into the Redis key");
        key.Should().NotContain(lon.ToString("R", CultureInfo.InvariantCulture),
            "exact longitude must not leak into the Redis key");
        key.Should().NotContain("50.0", "no recognizable coordinate fragment may leak");
        key.Should().NotContain("19.9", "no recognizable coordinate fragment may leak");
    }

    [Fact]
    public void Two_detections_on_one_camera_get_two_keys_when_the_producer_supplies_an_event_id()
    {
        var deviceId = Guid.NewGuid();
        var first = CameraDetection(deviceId, eventId: "1786874002.027616-splwt1");
        var second = CameraDetection(deviceId, eventId: "1786874019.914028-qq31mo");

        FireDedupKey.ForEvent(first).Should().NotBe(FireDedupKey.ForEvent(second));
    }

    [Fact]
    public void One_detection_seen_by_two_replicas_still_gets_one_key()
    {
        var deviceId = Guid.NewGuid();
        var onReplicaA = CameraDetection(deviceId, eventId: "1786874002.027616-splwt1");
        var onReplicaB = CameraDetection(deviceId, eventId: "1786874002.027616-splwt1",
            occurredAtUtc: DateTimeOffset.UnixEpoch.AddMilliseconds(742));

        FireDedupKey.ForEvent(onReplicaA).Should().Be(FireDedupKey.ForEvent(onReplicaB));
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
        FireDedupKey.ForEvent(press).Should().NotBe(FireDedupKey.ForEvent(nextPress),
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

        FireDedupKey.ForEvent(first).Should().NotBe(FireDedupKey.ForEvent(second),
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

        FireDedupKey.ForEvent(first).Should().NotBe(FireDedupKey.ForEvent(second),
            "the device-reported observed-at still tells the two presses apart under a shared event id");
    }

    [Fact]
    public void The_event_id_is_normalised_the_way_the_history_row_normalises_it()
    {
        var deviceId = Guid.NewGuid();

        FireDedupKey.ForEvent(CameraDetection(deviceId, "  1786874002.027616-splwt1  "))
            .Should().Be(FireDedupKey.ForEvent(CameraDetection(deviceId, "1786874002.027616-splwt1")),
                "the history row and the media route both see the trimmed id, so the key must hash the trimmed id");
        FireDedupKey.ForEvent(CameraDetection(deviceId, "   "))
            .Should().Be(FireDedupKey.ForEvent(CameraDetection(deviceId, eventId: null)),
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
    public async Task TriggerContext_keyed_fire_forwards_the_key()
    {
        string? captured = "unset";
        var ctx = new TriggerContext(Guid.NewGuid(), (key, _, _) => { captured = key; return Task.CompletedTask; });

        await ctx.FireAsync("state:dev|obs:X", null, CancellationToken.None);
        captured.Should().Be("state:dev|obs:X");
    }

    [Fact]
    public async Task TriggerContext_fire_without_a_key_passes_null_key()
    {
        string? captured = "unset";
        var ctx = new TriggerContext(Guid.NewGuid(), (key, _, _) => { captured = key; return Task.CompletedTask; });

        await ctx.FireAsync(null, null, CancellationToken.None);
        captured.Should().BeNull("a null key degrades open (no dedup)");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_fire_without_a_key_is_not_given_one_by_its_trigger_scope(string? eventKey)
    {
        FireDedupKey.ScopedToTrigger(Guid.NewGuid(), eventKey).Should().BeNullOrEmpty();
    }

    [Fact]
    public void Only_a_state_key_without_a_source_observed_at_is_payload_named()
    {
        var untimed = new DeviceStateSnapshot(Device, "z2m/motion", "{\"occupancy\":true}", DateTimeOffset.UtcNow);
        var timed = untimed with { SourceTimestampUtc = new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero) };

        FireDedupKey.IsPayloadNamed(FireDedupKey.ForState(untimed)).Should().BeTrue("two identical edges share this key");
        FireDedupKey.IsPayloadNamed(FireDedupKey.ForState(timed)).Should().BeFalse("the observed-at names the occurrence");
    }

    [Fact]
    public void An_event_fire_key_is_occurrence_named_by_its_observed_at_alone()
    {
        var press = new DeviceEventSnapshot(Device, "button.singleClick", new DeviceEventPayload(ButtonIndex: 1) { EventId = "obj-1" },
            DateTimeOffset.UtcNow, RawPayload: "{\"action\":\"single\"}");

        FireDedupKey.IsPayloadNamed(FireDedupKey.ForEventFire(press)).Should().BeTrue(
            "a producer id such as a tracked-object id is shared by several events");
        var timed = press with { ObservedAtUtc = new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero) };
        FireDedupKey.ForEventFire(timed).Should().Be(FireDedupKey.ForEvent(timed));
        FireDedupKey.IsPayloadNamed(FireDedupKey.ForEventFire(timed)).Should().BeFalse();
    }

    [Fact]
    public void A_scoped_payload_named_key_keeps_the_marker_in_front_and_stays_per_trigger()
    {
        var key = FireDedupKey.ForState(new DeviceStateSnapshot(Device, "z2m/motion", "{\"occupancy\":true}", DateTimeOffset.UtcNow));
        var first = FireDedupKey.ScopedToTrigger(Guid.NewGuid(), key);
        var second = FireDedupKey.ScopedToTrigger(Guid.NewGuid(), key);

        FireDedupKey.IsPayloadNamed(first).Should().BeTrue("the claim reads the marker after the trigger scope is added");
        first.Should().NotBe(second, "each trigger holds its own key, so one trigger's holder never refuses another's");
        FireDedupKey.IsPayloadNamed(FireDedupKey.ScopedToTrigger(Guid.NewGuid(), "state:dev|obs:X")).Should().BeFalse();
    }
}
