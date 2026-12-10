using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class OccurrenceLogTests
{
    private static readonly Guid Incarnation = Guid.NewGuid();
    private readonly MutableClock _clock = new(new DateTimeOffset(2026, 9, 26, 10, 0, 0, TimeSpan.Zero));

    private OccurrenceLog NewLog() => new("replica-A", Incarnation, _clock);

    private static FaultSubject Instance(Guid id) => new FaultSubject.Instance(id);

    [Fact]
    public void An_occurrence_is_keyed_by_replica_incarnation_subject_and_version()
    {
        var id = Guid.NewGuid();

        var occurrence = NewLog().Record("zwave", Instance(id), "2.0.0", "StartAsync threw")!;

        occurrence.Key.Should().Be(new OccurrenceKey("replica-A", Incarnation, Instance(id), "2.0.0"));
        occurrence.PluginTypeId.Should().Be("zwave");
        occurrence.Count.Should().Be(1);
        occurrence.FirstSequence.Should().Be(occurrence.LatestSequence);
        occurrence.LatestReason.Should().Be("StartAsync threw");
        occurrence.LatestAtUtc.Should().Be(_clock.UtcNow);
    }

    [Fact]
    public void A_repeat_of_the_same_key_coalesces_and_advances_the_latest_sequence_reason_and_time()
    {
        var log = NewLog();
        var id = Guid.NewGuid();
        var first = log.Record("zwave", Instance(id), "2.0.0", "a")!;
        log.Record("zwave", Instance(Guid.NewGuid()), "2.0.0", "another subject");
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);

        var again = log.Record("zwave", Instance(id), "2.0.0", "b")!;

        again.Count.Should().Be(2);
        again.FirstSequence.Should().Be(first.FirstSequence);
        again.LatestSequence.Should().Be(first.LatestSequence + 2, "the other subject took the sequence in between");
        again.LatestReason.Should().Be("b");
        again.LatestAtUtc.Should().Be(_clock.UtcNow);
        log.ForType("zwave").Should().HaveCount(2);
    }

    [Fact]
    public void Another_version_of_the_same_subject_is_another_key()
    {
        var log = NewLog();
        var id = Guid.NewGuid();

        log.Record("zwave", Instance(id), "2.0.0", "a");
        log.Record("zwave", Instance(id), null, "b");

        log.ForType("zwave").Should().HaveCount(2);
    }

    [Fact]
    public void A_registration_named_in_another_case_is_the_same_key()
    {
        var log = NewLog();

        log.Record("Zwave", new FaultSubject.Registration("Zwave"), "2.0.0", "a");
        var again = log.Record("zwave", new FaultSubject.Registration("zwave"), "2.0.0", "b")!;

        again.Count.Should().Be(2);
        log.ForType("zwave").Should().ContainSingle();
    }

    [Fact]
    public void Occurrences_are_listed_per_type()
    {
        var log = NewLog();

        log.Record("zwave", Instance(Guid.NewGuid()), "2.0.0", "a");
        log.Record("matter", new FaultSubject.Registration("matter"), "1.0.0", "b");

        log.ForType("zwave").Should().ContainSingle();
        log.ForType("matter").Single().Key.Subject.Should().Be(new FaultSubject.Registration("matter"));
    }

    [Fact]
    public void After_freezing_nothing_is_recorded()
    {
        var log = NewLog();

        log.Freeze();

        log.Record("zwave", Instance(Guid.NewGuid()), "2.0.0", "during shutdown").Should().BeNull();
        log.ForType("zwave").Should().BeEmpty();
    }

    [Fact]
    public void An_absent_key_is_unacknowledged_and_a_stored_equal_sequence_is_acknowledged()
    {
        var occurrence = NewLog().Record("zwave", Instance(Guid.NewGuid()), "2.0.0", "a")!;

        Acknowledgement.IsUnacknowledged(occurrence, new Dictionary<OccurrenceKey, long>()).Should().BeTrue();
        Acknowledgement.IsUnacknowledged(
                occurrence, new Dictionary<OccurrenceKey, long> { [occurrence.Key] = occurrence.LatestSequence })
            .Should().BeFalse();
    }

    [Fact]
    public void A_repeat_after_the_acknowledgement_is_unacknowledged_again()
    {
        var log = NewLog();
        var id = Guid.NewGuid();
        var first = log.Record("zwave", Instance(id), "2.0.0", "a")!;

        var again = log.Record("zwave", Instance(id), "2.0.0", "a")!;

        Acknowledgement.IsUnacknowledged(again, new Dictionary<OccurrenceKey, long> { [first.Key] = first.LatestSequence })
            .Should().BeTrue();
    }

    [Fact]
    public void A_new_incarnation_is_a_new_key_and_so_unacknowledged()
    {
        var id = Guid.NewGuid();
        var old = new OccurrenceLog("replica-A", Guid.NewGuid(), _clock).Record("zwave", Instance(id), "2.0.0", "a")!;

        var fresh = NewLog().Record("zwave", Instance(id), "2.0.0", "a")!;

        Acknowledgement.IsUnacknowledged(fresh, new Dictionary<OccurrenceKey, long> { [old.Key] = long.MaxValue })
            .Should().BeTrue();
    }

    [Fact]
    public void A_repeated_reason_of_the_same_key_is_not_recorded_again()
    {
        var log = NewLog();
        var id = Guid.NewGuid();
        var first = log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "a")!;

        log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "a").Should().BeNull();

        var kept = log.ForType("zwave").Should().ContainSingle().Subject;
        kept.Count.Should().Be(1);
        kept.LatestSequence.Should().Be(first.LatestSequence);
    }

    [Fact]
    public void Another_reason_or_another_key_is_recorded()
    {
        var log = NewLog();
        var id = Guid.NewGuid();
        log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "a");

        var otherReason = log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "b");
        var otherVersion = log.RecordUnlessRepeated("zwave", Instance(id), "3.0.0", "b");
        var otherSubject = log.RecordUnlessRepeated("zwave", Instance(Guid.NewGuid()), "2.0.0", "b");
        var back = log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "a");

        otherReason!.Count.Should().Be(2);
        otherVersion!.Count.Should().Be(1);
        otherSubject!.Count.Should().Be(1);
        back!.Count.Should().Be(3);
    }

    [Fact]
    public void A_reason_recorded_the_ordinary_way_counts_as_the_latest_for_the_repeat_check()
    {
        var log = NewLog();
        var id = Guid.NewGuid();
        log.Record("zwave", Instance(id), "2.0.0", "a");

        log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "a").Should().BeNull();
    }

    [Fact]
    public void A_repeated_reason_is_recorded_again_once_the_stretch_of_its_subject_has_ended()
    {
        var log = NewLog();
        var id = Guid.NewGuid();
        log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "a");
        log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "a").Should().BeNull();

        log.EndStretch(Instance(Guid.NewGuid()));
        log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "a").Should().BeNull("another subject's stretch ended");

        log.EndStretch(Instance(id));
        log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "a")!.Count.Should().Be(2);
        log.RecordUnlessRepeated("zwave", Instance(id), "2.0.0", "a").Should().BeNull("the new stretch is under way");
    }

    private sealed class MutableClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }
}
