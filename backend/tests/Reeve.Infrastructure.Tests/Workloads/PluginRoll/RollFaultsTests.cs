using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class RollFaultsTests
{
    private const string V = "2.6.0";
    private const string Me = "reeve-backend-0";
    private const string Peer = "reeve-backend-1";
    private static readonly DateTimeOffset T0 = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid MyIncarnation = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid PeerIncarnation = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid InstanceA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid InstanceB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly IReadOnlyDictionary<string, long> NothingAcknowledged = new Dictionary<string, long>();

    private static FaultOccurrences Occurrence(
        string replica, Guid incarnation, FaultSubject subject, string? version, long sequence, int count = 1,
        string reason = "boom") =>
        new(new OccurrenceKey(replica, incarnation, subject, version), "zwave", 1, sequence, count, reason, T0);

    private static FaultSubject Instance(Guid id) => new FaultSubject.Instance(id);

    private static ReplicaTypeReport Report(
        string replica, Guid incarnation, SafeModeCause safeMode, params FaultOccurrences[] occurrences) =>
        new(replica, "zwave", incarnation, 1, ReplicaTypeState.LoadedAt, V, safeMode, occurrences);

    private static TypeRuntimeState Own(SafeModeCause safeMode = SafeModeCause.Off, params FaultOccurrences[] occurrences) =>
        new("zwave", ReplicaTypeState.LoadedAt, V, safeMode, occurrences);

    private static IReadOnlyDictionary<string, RollFaultEntry> Faults(
        IReadOnlyList<ReplicaTypeReport> census, TypeRuntimeState? own = null, IReadOnlyDictionary<string, long>? acknowledged = null) =>
        RollFaults.Unacknowledged(V, census, own ?? Own(), Me, MyIncarnation, acknowledged ?? NothingAcknowledged);

    private static Dictionary<string, long> Acknowledged(string key, long sequence) => new() { [key] = sequence };

    [Fact]
    public void An_unacknowledged_occurrence_at_the_target_in_a_census_report_is_a_fault()
    {
        var occurrence = Occurrence(Peer, PeerIncarnation, Instance(InstanceA), V, sequence: 7, count: 2, reason: "boom");

        var faults = Faults([Report(Peer, PeerIncarnation, SafeModeCause.Off, occurrence)]);

        faults.Should().Equal(new Dictionary<string, RollFaultEntry>
        {
            [RollFaultKey.Of(occurrence.Key)] = new(7, 2, "boom", Peer),
        });
    }

    [Fact]
    public void An_unacknowledged_occurrence_at_the_target_in_this_replicas_own_read_is_a_fault()
    {
        var occurrence = Occurrence(Me, MyIncarnation, Instance(InstanceA), V, sequence: 3, reason: "restore threw");

        var faults = Faults([], Own(SafeModeCause.Off, occurrence));

        faults.Should().Equal(new Dictionary<string, RollFaultEntry>
        {
            [RollFaultKey.Of(occurrence.Key)] = new(3, 1, "restore threw", Me),
        });
    }

    [Fact]
    public void An_occurrence_at_another_version_or_at_none_is_not_a_fault()
    {
        var elsewhere = Occurrence(Peer, PeerIncarnation, Instance(InstanceA), "2.5.0", sequence: 4);
        var unversioned = Occurrence(Me, MyIncarnation, Instance(InstanceB), null, sequence: 5);

        Faults([Report(Peer, PeerIncarnation, SafeModeCause.Off, elsewhere)], Own(SafeModeCause.Off, unversioned))
            .Should().BeEmpty();
    }

    [Fact]
    public void An_absent_key_is_unacknowledged_and_an_equal_acknowledged_sequence_is_not()
    {
        var occurrence = Occurrence(Peer, PeerIncarnation, Instance(InstanceA), V, sequence: 5);
        var key = RollFaultKey.Of(occurrence.Key);
        var census = new[] { Report(Peer, PeerIncarnation, SafeModeCause.Off, occurrence) };

        RollFaults.IsUnacknowledged(key, 5, NothingAcknowledged).Should().BeTrue();
        RollFaults.IsUnacknowledged(key, 5, Acknowledged(key, 5)).Should().BeFalse();
        Faults(census).Should().ContainKey(key);
        Faults(census, acknowledged: Acknowledged(key, 5)).Should().BeEmpty();
    }

    [Fact]
    public void A_higher_sequence_than_the_acknowledged_one_is_unacknowledged_again()
    {
        var occurrence = Occurrence(Peer, PeerIncarnation, Instance(InstanceA), V, sequence: 6);
        var key = RollFaultKey.Of(occurrence.Key);

        RollFaults.IsUnacknowledged(key, 6, Acknowledged(key, 5)).Should().BeTrue();
        Faults([Report(Peer, PeerIncarnation, SafeModeCause.Off, occurrence)], acknowledged: Acknowledged(key, 5))
            .Should().ContainKey(key).WhoseValue.LatestSequence.Should().Be(6);
    }

    [Fact]
    public void Auto_safe_mode_is_a_fault_keyed_by_replica_incarnation_and_the_target_at_sequence_zero()
    {
        var faults = Faults(
            [Report(Peer, PeerIncarnation, SafeModeCause.AutoAfterBootFailures)], Own(SafeModeCause.AutoAfterBootFailures));

        var peerKey = RollFaultKey.SafeMode(Peer, PeerIncarnation, V);
        var myKey = RollFaultKey.SafeMode(Me, MyIncarnation, V);
        faults.Keys.Should().BeEquivalentTo([peerKey, myKey]);
        faults[peerKey].Should().Match<RollFaultEntry>(e => e.LatestSequence == 0 && e.ReplicaId == Peer);
        faults[myKey].Should().Match<RollFaultEntry>(e => e.LatestSequence == 0 && e.ReplicaId == Me);
        JsonSerializer.Deserialize<string?[]>(peerKey).Should()
            .Equal(Peer, PeerIncarnation.ToString("N"), "safe-mode", V);
        RollFaultKey.SafeMode(Peer, PeerIncarnation, "2.7.0").Should().NotBe(peerKey);

        Faults([Report(Peer, PeerIncarnation, SafeModeCause.AutoAfterBootFailures)], acknowledged: Acknowledged(peerKey, 0))
            .Should().BeEmpty("a Retry acknowledges the safe mode it was shown");
    }

    [Fact]
    public void Manual_safe_mode_is_not_a_fault() =>
        Faults([Report(Peer, PeerIncarnation, SafeModeCause.Manual)], Own(SafeModeCause.Manual)).Should().BeEmpty();

    [Fact]
    public void A_new_incarnation_in_auto_safe_mode_is_a_new_key()
    {
        var next = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
        var acknowledged = Acknowledged(RollFaultKey.SafeMode(Peer, PeerIncarnation, V), 0);

        Faults([Report(Peer, next, SafeModeCause.AutoAfterBootFailures)], acknowledged: acknowledged)
            .Keys.Should().Equal(RollFaultKey.SafeMode(Peer, next, V));
    }

    [Fact]
    public void The_same_occurrence_seen_twice_is_one_key()
    {
        var published = Occurrence(Me, MyIncarnation, new FaultSubject.Registration(" ZWave "), V, sequence: 3);
        var live = Occurrence(Me, MyIncarnation, new FaultSubject.Registration("zwave"), V, sequence: 4, count: 2);

        var faults = Faults([Report(Me, MyIncarnation, SafeModeCause.Off, published)], Own(SafeModeCause.Off, live));

        RollFaultKey.Of(published.Key).Should().Be(RollFaultKey.Of(live.Key));
        faults.Should().ContainSingle().Which.Value.Should().Be(new RollFaultEntry(4, 2, "boom", Me));
    }

    [Fact]
    public void Two_subjects_or_two_incarnations_are_two_keys()
    {
        var otherIncarnation = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

        var faults = Faults(
        [
            Report(Peer, PeerIncarnation, SafeModeCause.Off,
                Occurrence(Peer, PeerIncarnation, Instance(InstanceA), V, 1),
                Occurrence(Peer, PeerIncarnation, Instance(InstanceB), V, 2),
                Occurrence(Peer, PeerIncarnation, new FaultSubject.Registration("zwave"), V, 3)),
            Report(Peer, otherIncarnation, SafeModeCause.Off,
                Occurrence(Peer, otherIncarnation, Instance(InstanceA), V, 1)),
        ]);

        faults.Should().HaveCount(4);
    }

    [Fact]
    public void A_key_round_trips_through_its_json_array_even_with_separator_characters_in_the_replica_id()
    {
        const string awkward = "a\",\"b|c:d]";
        var key = RollFaultKey.Of(new OccurrenceKey(awkward, MyIncarnation, Instance(InstanceA), V));

        JsonSerializer.Deserialize<string?[]>(key).Should()
            .Equal(awkward, MyIncarnation.ToString("N"), $"instance:{InstanceA:D}", V);
        JsonSerializer.Deserialize<string?[]>(RollFaultKey.Of(
                new OccurrenceKey(Peer, MyIncarnation, new FaultSubject.Registration("ZWave"), V)))
            .Should().Equal(Peer, MyIncarnation.ToString("N"), "registration:zwave", V);
    }

    [Fact]
    public void A_long_reason_is_truncated_before_it_is_stored()
    {
        var reason = new string('x', 2000);

        var entry = Faults([], Own(SafeModeCause.Off, Occurrence(Me, MyIncarnation, Instance(InstanceA), V, 1, reason: reason)))
            .Values.Single();

        entry.Reason.Length.Should().BeLessThan(reason.Length).And.BeGreaterThan(0);
        reason.Should().StartWith(entry.Reason);
    }

    [Fact]
    public void Plan_adds_a_key_when_a_fault_is_not_listed()
    {
        var listed = new Dictionary<string, RollFaultEntry> { ["k0"] = new(4, 1, "old", Peer) };
        var incoming = new Dictionary<string, RollFaultEntry>
        {
            ["k0"] = new(4, 1, "old", Peer),
            ["k1"] = new(2, 1, "new", Me),
        };

        RollFaults.Plan(incoming, null).Should().BeEquivalentTo(new RollFaultWrite(
            new Dictionary<string, RollFaultEntry> { ["k0"] = incoming["k0"], ["k1"] = incoming["k1"] }, true, "old", Peer));
        RollFaults.Plan(incoming, listed).Should().BeEquivalentTo(new RollFaultWrite(
            new Dictionary<string, RollFaultEntry> { ["k0"] = listed["k0"], ["k1"] = incoming["k1"] }, true, "new", Me));
    }

    [Fact]
    public void Plan_refreshes_a_listed_key_whose_sequence_grew_without_adding_one()
    {
        var listed = new Dictionary<string, RollFaultEntry>
        {
            ["k"] = new(5, 2, "old", Peer),
            ["other"] = new(9, 1, "kept", Me),
        };
        var incoming = new Dictionary<string, RollFaultEntry> { ["k"] = new(8, 3, "again", Peer) };

        RollFaults.Plan(incoming, listed).Should().BeEquivalentTo(new RollFaultWrite(
            new Dictionary<string, RollFaultEntry> { ["k"] = new(8, 3, "again", Peer), ["other"] = listed["other"] },
            false, null, null));
    }

    [Fact]
    public void Plan_writes_nothing_when_every_fault_is_listed_at_its_sequence()
    {
        var listed = new Dictionary<string, RollFaultEntry> { ["k"] = new(5, 2, "old", Peer) };

        RollFaults.Plan(new Dictionary<string, RollFaultEntry> { ["k"] = new(5, 2, "old", Peer) }, listed).Should().BeNull();
        RollFaults.Plan(new Dictionary<string, RollFaultEntry>(), listed).Should().BeNull();
        RollFaults.Plan(new Dictionary<string, RollFaultEntry>(), null).Should().BeNull();
    }

    [Fact]
    public void Plan_never_moves_a_listed_sequence_backwards()
    {
        var listed = new Dictionary<string, RollFaultEntry> { ["k"] = new(8, 3, "newer", Peer) };

        RollFaults.Plan(new Dictionary<string, RollFaultEntry> { ["k"] = new(5, 2, "older", Peer) }, listed)
            .Should().BeNull();
        RollFaults.Plan(
                new Dictionary<string, RollFaultEntry> { ["k"] = new(5, 2, "older", Peer), ["k2"] = new(1, 1, "new", Me) },
                listed)!
            .Faults["k"].Should().Be(listed["k"]);
    }

    [Fact]
    public void Faults_and_acknowledgements_round_trip_through_their_json()
    {
        var faults = new Dictionary<string, RollFaultEntry>
        {
            [RollFaultKey.Of(new OccurrenceKey(Peer, PeerIncarnation, Instance(InstanceA), V))] = new(12, 2, "boom", Peer),
            [RollFaultKey.SafeMode(Me, MyIncarnation, V)] = new(0, 1, "safe mode", Me),
        };

        RollFaults.DecodeFaults(RollFaults.EncodeFaults(faults)).Should().Equal(faults);
        RollFaults.DecodeFaults(null).Should().BeEmpty();
        RollFaults.DecodeFaults("""{ "k": { "latestSequence": 12, "count": 2, "reason": "r", "replicaId": "x" } }""")
            .Should().Equal(new Dictionary<string, RollFaultEntry> { ["k"] = new(12, 2, "r", "x") });
        RollFaults.DecodeAcknowledged("""{ "k": 12, "j": 0 }""").Should()
            .Equal(new Dictionary<string, long> { ["k"] = 12, ["j"] = 0 });

        var withoutSequence = () => RollFaults.DecodeFaults("""{ "k": { "count": 2, "reason": "r", "replicaId": "x" } }""");
        withoutSequence.Should().Throw<JsonException>();
    }
}
