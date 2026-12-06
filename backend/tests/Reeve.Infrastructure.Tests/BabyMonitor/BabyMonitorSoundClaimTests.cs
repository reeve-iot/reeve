using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorSoundClaimTests
{
    [Fact]
    public void Per_replica_occurrence_stamps_do_not_change_a_broadcast_claim()
    {
        var first = Snapshot(eventId: "evt-1", occurred: DateTimeOffset.UtcNow);
        var second = first with { OccurredAtUtc = first.OccurredAtUtc.AddMilliseconds(80) };

        BabyMonitorSoundClaim.For(first).Key.Should().Be(BabyMonitorSoundClaim.For(second).Key);
        BabyMonitorSoundClaim.For(first).Window.Should().Be(BabyMonitorSoundClaim.For(second).Window);
    }

    [Fact]
    public void Different_event_ids_claim_different_events()
    {
        var device = Guid.NewGuid();
        var first = Snapshot(device, eventId: "evt-1");
        var second = Snapshot(device, eventId: "evt-2");

        BabyMonitorSoundClaim.For(first).Key.Should().NotBe(BabyMonitorSoundClaim.For(second).Key);
    }

    [Fact]
    public void Same_event_id_is_stable_when_replica_occurrence_stamp_differs()
    {
        var first = Snapshot(eventId: "evt-1");
        var second = first with { OccurredAtUtc = first.OccurredAtUtc.AddSeconds(1) };

        BabyMonitorSoundClaim.For(first).Key.Should().Be(BabyMonitorSoundClaim.For(second).Key);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Either_raw_payload_or_observed_time_identifies_an_event(bool hasRaw, bool hasObserved)
    {
        var snapshot = Snapshot(eventId: null,
            rawPayload: hasRaw ? "vendor-payload" : null,
            observedAt: hasObserved ? DateTimeOffset.UtcNow : null);

        var identified = BabyMonitorSoundClaim.For(snapshot);
        var anonymous = BabyMonitorSoundClaim.For(snapshot with
        {
            RawPayload = null,
            ObservedAtUtc = null,
            Payload = snapshot.Payload with { EventId = null }
        });
        identified.Key.Should().NotBe(anonymous.Key);
        identified.Window.Should().BeGreaterThan(anonymous.Window);
        identified.Window.Should().Be(BabyMonitorSoundClaim.For(Snapshot(eventId: "explicit")).Window);
    }

    [Fact]
    public void Event_without_stable_identity_uses_device_and_normalised_class_for_short_window()
    {
        var device = Guid.NewGuid();
        var upper = Snapshot(device, "Crying");
        var lower = Snapshot(device, "crying");
        var other = Snapshot(device, "barking");
        var anotherCamera = Snapshot(Guid.NewGuid(), "crying");

        var claim = BabyMonitorSoundClaim.For(upper);
        claim.Key.Should().Be(BabyMonitorSoundClaim.For(lower).Key);
        claim.Key.Should().NotBe(BabyMonitorSoundClaim.For(other).Key);
        claim.Key.Should().NotBe(BabyMonitorSoundClaim.For(anotherCamera).Key);
    }

    [Fact]
    public async Task One_sound_seen_by_two_replicas_is_claimed_once_and_a_different_sound_is_claimed_again()
    {
        var store = new FakeRedisClaims();
        using var firstRig = new WindowClaimRig(store);
        using var secondRig = new WindowClaimRig(store);
        var first = new ClusterBabyMonitorSoundClaim(firstRig.Claim);
        var second = new ClusterBabyMonitorSoundClaim(secondRig.Claim);
        var device = Guid.NewGuid();
        var heard = Snapshot(device, eventId: "evt-1");

        (await first.TryClaimAsync(heard, CancellationToken.None)).Should().BeTrue();
        (await second.TryClaimAsync(heard with { OccurredAtUtc = heard.OccurredAtUtc.AddMilliseconds(40) }, CancellationToken.None)).Should().BeFalse();
        (await second.TryClaimAsync(Snapshot(device, eventId: "evt-2"), CancellationToken.None)).Should().BeTrue();
        store.Released.Should().BeEmpty("a sound claim holds its window");
    }

    [Fact]
    public async Task Identityless_sounds_hold_the_short_window_and_identified_ones_the_long_one()
    {
        var store = new FakeRedisClaims();
        using var rig = new WindowClaimRig(store);
        var claim = new ClusterBabyMonitorSoundClaim(rig.Claim);

        await claim.TryClaimAsync(Snapshot(eventId: "evt-1"), CancellationToken.None);
        await claim.TryClaimAsync(Snapshot(), CancellationToken.None);

        store.Calls.Select(call => call.Ttl).Should().Equal(BabyMonitorSoundClaim.IdentifiedWindow, BabyMonitorSoundClaim.AnonymousWindow);
    }

    [Fact]
    public async Task A_claim_the_library_cannot_decide_counts_the_detection_and_a_fenced_replica_leaves_it_to_a_peer()
    {
        var store = new FakeRedisClaims();
        using var rig = new WindowClaimRig(store);
        var claim = new ClusterBabyMonitorSoundClaim(rig.Claim);

        store.Throw = new RedisTimeoutException(CommandFlags.None, "timeout", CommandStatus.Unknown);
        (await claim.TryClaimAsync(Snapshot(eventId: "evt-1"), CancellationToken.None)).Should().BeTrue();
        store.Throw = null;
        store.Script = _ => new ClaimResult.NotServing();
        (await claim.TryClaimAsync(Snapshot(eventId: "evt-2"), CancellationToken.None)).Should().BeFalse();
    }

    private static DeviceEventSnapshot Snapshot(Guid? deviceId = null, string? soundClass = "crying",
        string? eventId = null, string? rawPayload = null, DateTimeOffset? observedAt = null,
        DateTimeOffset? occurred = null)
    {
        var payload = new DeviceEventPayload(Confidence: .8) { SoundClass = soundClass, EventId = eventId };
        return new DeviceEventSnapshot(deviceId ?? Guid.NewGuid(), DeviceEventTypeTokens.CameraSoundDetected,
            payload, occurred ?? DateTimeOffset.UtcNow, rawPayload, observedAt);
    }
}
