using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class FireHolderAcrossReplicasTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);
    private static readonly Guid TriggerId = Guid.NewGuid();
    private static readonly Guid Device = Guid.NewGuid();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly FireClaims _claims;

    public FireHolderAcrossReplicasTests() => _claims = new FireClaims(_time);

    private static TimeSpan Seconds(double value) => TimeSpan.FromSeconds(value);

    [Fact]
    public async Task One_untimed_state_broadcast_seen_by_two_replicas_runs_once()
    {
        var (a, b) = (await StateReplicaAsync("A"), await StateReplicaAsync("B"));
        await BroadcastAsync([a, b], Motion(false));

        await BroadcastAsync([a, b], Motion(true));

        _claims.Runs.Should().Be(1, "both replicas fire on the one edge, and the holder's claim refuses the copy");
    }

    [Fact]
    public async Task A_canonical_state_with_no_raw_payload_or_observed_at_seen_by_two_replicas_runs_once()
    {
        var (a, b) = (await StateReplicaAsync("A"), await StateReplicaAsync("B"));
        await BroadcastAsync([a, b], DriverMotion(false));

        await BroadcastAsync([a, b], DriverMotion(true));
        _time.Advance(Seconds(2));
        await BroadcastAsync([b, a], DriverMotion(false));
        await BroadcastAsync([b, a], DriverMotion(true));

        _claims.Runs.Should().Be(2, "each edge runs once across the replicas, and an identical later edge still runs");
        _claims.Keys.Should().NotBeEmpty().And.OnlyContain(key => !string.IsNullOrEmpty(key), "an unkeyed fire would run on every replica");
    }

    [Fact]
    public async Task Identical_untimed_state_edges_two_seconds_apart_on_two_replicas_both_run()
    {
        var (a, b) = (await StateReplicaAsync("A"), await StateReplicaAsync("B"));
        await BroadcastAsync([a, b], Motion(false));

        await BroadcastAsync([a, b], Motion(true));
        _time.Advance(Seconds(1));
        await BroadcastAsync([a, b], Motion(false));
        _time.Advance(Seconds(1));
        await BroadcastAsync([b, a], Motion(true));

        _claims.Runs.Should().Be(2, "the second edge is a new motion with the same payload, and its holder runs it");
    }

    [Fact]
    public async Task A_replica_that_missed_two_repeats_never_runs_a_later_one_twice()
    {
        var (a, b) = (await StateReplicaAsync("A"), await StateReplicaAsync("B"));
        await BroadcastAsync([a, b], Motion(false));

        await BroadcastAsync([a], Motion(true));
        await BroadcastAsync([a], Motion(false));
        _time.Advance(Seconds(3));
        await BroadcastAsync([a], Motion(true));
        await BroadcastAsync([a, b], Motion(false));
        _time.Advance(Seconds(3));
        await BroadcastAsync([b, a], Motion(true));
        await BroadcastAsync([a, b], Motion(false));
        _time.Advance(Seconds(3));
        await BroadcastAsync([b, a], Motion(true));

        _claims.Runs.Should().Be(4, "each of the four edges runs once, on the replica that holds the key");
        _claims.RunsBy("B").Should().Be(0, "the lagging replica's copies are refused while the holder renews the window");
    }

    [Fact]
    public async Task A_restarted_replica_is_another_holder_and_never_runs_a_copy()
    {
        var a = await StateReplicaAsync("A");
        var b = await StateReplicaAsync("B");
        await BroadcastAsync([a, b], Motion(false));
        await BroadcastAsync([b, a], Motion(true));

        var restarted = await StateReplicaAsync("B'");
        await BroadcastAsync([a, restarted], Motion(false));
        _time.Advance(Seconds(2));
        await BroadcastAsync([restarted, a], Motion(true));

        _claims.Runs.Should().Be(1, "B held the key and its restarted process is refused it, so the repeat under-fires");
        _claims.RunsBy("B'").Should().Be(0);
    }

    [Fact]
    public async Task A_repeat_only_a_non_holder_sees_is_not_run()
    {
        var (a, b) = (await StateReplicaAsync("A"), await StateReplicaAsync("B"));
        await BroadcastAsync([a, b], Motion(false));
        await BroadcastAsync([a, b], Motion(true));

        await BroadcastAsync([a, b], Motion(false));
        _time.Advance(Seconds(2));
        await BroadcastAsync([b], Motion(true));

        _claims.Runs.Should().Be(1);
    }

    [Fact]
    public async Task A_holder_repeat_at_the_end_of_the_window_renews_it_against_a_late_copy()
    {
        var (a, b) = (await StateReplicaAsync("A"), await StateReplicaAsync("B"));
        await BroadcastAsync([a, b], Motion(false));
        await BroadcastAsync([a, b], Motion(true));
        await BroadcastAsync([a, b], Motion(false));

        _time.Advance(Seconds(4.9));
        await BroadcastAsync([a], Motion(true));
        _time.Advance(Seconds(0.2));
        await BroadcastAsync([b], Motion(true));

        _claims.Runs.Should().Be(2, "the holder's repeat renewed the window, so B's late copy of it is refused");
    }

    [Fact]
    public async Task Identical_unidentified_button_presses_two_seconds_apart_on_two_replicas_both_run()
    {
        var (a, b) = (await EventReplicaAsync("A"), await EventReplicaAsync("B"));

        await BroadcastAsync([a, b], Press(observedAt: null));
        _claims.Runs.Should().Be(1, "one press seen by two replicas runs once");

        _time.Advance(Seconds(2));
        await BroadcastAsync([b, a], Press(observedAt: null));

        _claims.Runs.Should().Be(2, "a payload with no observed-at cannot tell two presses apart by itself");
    }

    [Fact]
    public async Task A_producer_event_id_without_an_observed_at_does_not_name_the_press()
    {
        var (a, b) = (await EventReplicaAsync("A"), await EventReplicaAsync("B"));

        await BroadcastAsync([a, b], Press(observedAt: null, eventId: "tracked-object-1"));
        _time.Advance(Seconds(2));
        await BroadcastAsync([a, b], Press(observedAt: null, eventId: "tracked-object-1"));

        _claims.Runs.Should().Be(2, "an id the producer reuses for one tracked object is not a per-occurrence id");
    }

    [Fact]
    public async Task A_timed_event_delivered_twice_to_one_replica_still_runs_once()
    {
        var a = await EventReplicaAsync("A");
        var observed = new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);

        await BroadcastAsync([a], Press(observed));
        await BroadcastAsync([a], Press(observed));

        _claims.Runs.Should().Be(1, "an observed-at names the occurrence, so a redelivery is the same press");
    }

    [Fact]
    public async Task Identical_helper_edges_emitted_on_two_replicas_both_run()
    {
        var helperId = Guid.NewGuid();
        var a = await HelperReplicaAsync("A", helperId);
        var b = await HelperReplicaAsync("B", helperId);

        await a("off", "on");
        _time.Advance(Seconds(1));
        await b("off", "on");

        _claims.Runs.Should().Be(2, "the emitter stamps its own time, so the two edges have two keys");
    }

    private async Task<Func<object, Task>> StateReplicaAsync(string replica)
    {
        var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var plugin = new StateChangeTriggerPlugin(feed, new Dictionary<string, string>
        {
            ["deviceId"] = Device.ToString(),
            ["canonicalCapabilityKey"] = "motion.detected",
            ["toValue"] = "true",
        });
        await plugin.StartAsync(Context(replica), CancellationToken.None);
        return s => feed.PublishAsync((DeviceStateSnapshot)s, CancellationToken.None);
    }

    private async Task<Func<object, Task>> EventReplicaAsync(string replica)
    {
        var feed = new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);
        var plugin = new DeviceEventTriggerPlugin(feed, new Dictionary<string, string>
        {
            ["deviceId"] = Device.ToString(),
            ["eventType"] = "button.singleClick",
        });
        await plugin.StartAsync(Context(replica), CancellationToken.None);
        return s => feed.PublishAsync((DeviceEventSnapshot)s, CancellationToken.None);
    }

    private async Task<Func<string, string, Task>> HelperReplicaAsync(string replica, Guid helperId)
    {
        var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var plugin = new StateChangeTriggerPlugin(feed, new Dictionary<string, string>
        {
            ["helperId"] = helperId.ToString(),
            ["toValue"] = "on",
        });
        await plugin.StartAsync(Context(replica), CancellationToken.None);
        return (previous, next) => HelperEventState.EmitChangeAsync(
            feed, helperId, "hall", null, previous, next, _time.GetUtcNow(), CancellationToken.None);
    }

    private TriggerContext Context(string replica) => new(Guid.NewGuid(), (key, _, _) =>
    {
        _claims.Fire(replica, FireDedupKey.ScopedToTrigger(TriggerId, key));
        return Task.CompletedTask;
    });

    private static async Task BroadcastAsync(IEnumerable<Func<object, Task>> replicas, object snapshot)
    {
        foreach (var replica in replicas)
        {
            await replica(snapshot);
        }
    }

    private DeviceStateSnapshot Motion(bool detected) =>
        new(Device, "z2m/hallway-motion", detected ? "{\"occupancy\":true}" : "{\"occupancy\":false}", _time.GetUtcNow())
        {
            CanonicalState = new Dictionary<string, string?> { ["motion.detected"] = detected ? "true" : "false" },
        };

    private DeviceStateSnapshot DriverMotion(bool detected) =>
        new(Device, "driver/hallway-motion", string.Empty, _time.GetUtcNow())
        {
            CanonicalState = new Dictionary<string, string?> { ["motion.detected"] = detected ? "true" : "false" },
        };

    private DeviceEventSnapshot Press(DateTimeOffset? observedAt, string? eventId = null) =>
        new(Device, "button.singleClick", new DeviceEventPayload(ButtonIndex: 1) { EventId = eventId }, _time.GetUtcNow(),
            RawPayload: "{\"action\":\"single\"}", ObservedAtUtc: observedAt);

    private sealed class FireClaims(TimeProvider time)
    {
        private readonly Dictionary<string, (string Holder, DateTimeOffset Until)> _held = new(StringComparer.Ordinal);
        private readonly List<string> _runs = [];
        private readonly List<string?> _keys = [];

        public int Runs => _runs.Count;

        public IReadOnlyList<string?> Keys => _keys;

        public int RunsBy(string replica) => _runs.Count(run => run == replica);

        public void Fire(string replica, string? key)
        {
            var now = time.GetUtcNow();
            _keys.Add(key);
            if (key is not null && _held.TryGetValue(key, out var held) && held.Until > now)
            {
                if (!FireDedupKey.IsPayloadNamed(key) || held.Holder != replica)
                {
                    return;
                }
            }

            if (key is not null)
            {
                _held[key] = (replica, now + Window);
            }

            _runs.Add(replica);
        }
    }
}
