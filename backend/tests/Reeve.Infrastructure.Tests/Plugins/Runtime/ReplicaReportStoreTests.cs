using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class ReplicaReportStoreTests
{
    private static readonly Guid Old = Guid.NewGuid();
    private static readonly Guid New = Guid.NewGuid();

    private static ReplicaTypeReport Report(Guid incarnation, long sequence, string? version, string type = "zwave", string replica = "replica-A") =>
        new(replica, type, incarnation, sequence,
            version is null ? ReplicaTypeState.Booting : ReplicaTypeState.LoadedAt, version,
            SafeModeCause.Off, Array.Empty<FaultOccurrences>());

    [Fact]
    public void A_read_uses_only_the_census_incarnation()
    {
        var store = new ReplicaReportStore();

        store.Accept(Report(Old, 9, "2.0.0"));
        store.Accept(Report(New, 1, null));

        store.Read("replica-A", "zwave", censusIncarnation: New)!.Sequence.Should().Be(1);
        store.Read("replica-A", "zwave", censusIncarnation: Old)!.Version.Should().Be("2.0.0");
    }

    [Fact]
    public void A_report_ahead_of_a_stale_census_is_kept_and_used_once_the_census_catches_up()
    {
        var store = new ReplicaReportStore();

        store.Accept(Report(New, 1, "2.0.0"));

        store.Read("replica-A", "zwave", censusIncarnation: Old).Should().BeNull("no report from the census's life yet");
        store.Read("replica-A", "zwave", censusIncarnation: New)!.Version.Should().Be("2.0.0");
    }

    [Fact]
    public void A_higher_sequence_replaces_and_a_lower_one_is_ignored()
    {
        var store = new ReplicaReportStore();

        store.Accept(Report(New, 4, "1.0.0"));
        store.Accept(Report(New, 5, "2.0.0"));
        store.Accept(Report(New, 3, "0.9.0"));

        store.Read("replica-A", "zwave", New)!.Should().Match<ReplicaTypeReport>(r => r.Sequence == 5 && r.Version == "2.0.0");
    }

    [Fact]
    public void Reports_are_kept_per_type()
    {
        var store = new ReplicaReportStore();

        store.Accept(Report(New, 1, "2.0.0", type: "zwave"));
        store.Accept(Report(New, 2, "7.0.0", type: "matter"));

        store.Read("replica-A", "zwave", New)!.Version.Should().Be("2.0.0");
        store.Read("replica-A", "ZWave", New)!.Version.Should().Be("2.0.0", "type ids compare without case");
    }

    [Fact]
    public void Late_reports_of_dead_lives_do_not_push_out_the_current_one()
    {
        var store = new ReplicaReportStore();
        var current = Guid.NewGuid();

        store.Accept(Report(Guid.NewGuid(), 1, "1.0.0"));
        store.Accept(Report(current, 1, "2.0.0"));
        store.Accept(Report(Guid.NewGuid(), 7, "0.1.0"));
        store.Accept(Report(Guid.NewGuid(), 7, "0.2.0"));
        store.Accept(Report(Guid.NewGuid(), 7, "0.3.0"));

        store.Read("replica-A", "zwave", current)!.Version.Should().Be("2.0.0");
    }

    [Fact]
    public void Beyond_four_lives_the_one_whose_latest_report_is_oldest_goes_first()
    {
        var store = new ReplicaReportStore();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid(), e = Guid.NewGuid();

        store.Accept(Report(a, 1, "1.0.0"));
        store.Accept(Report(b, 1, "2.0.0"));
        store.Accept(Report(c, 1, "3.0.0"));
        store.Accept(Report(d, 1, "4.0.0"));
        store.Accept(Report(a, 2, "1.0.1"));
        store.Accept(Report(e, 1, "5.0.0"));

        store.Read("replica-A", "zwave", b).Should().BeNull("b reported least recently");
        store.Read("replica-A", "zwave", a)!.Version.Should().Be("1.0.1", "a's newer report kept it");
        store.Read("replica-A", "zwave", e)!.Version.Should().Be("5.0.0");
    }

    private static readonly TimeSpan Liveness = TimeSpan.FromSeconds(30);

    [Fact]
    public void A_replica_absent_for_two_liveness_windows_loses_every_life_and_type()
    {
        var time = new FakeTimeProvider();
        var store = new ReplicaReportStore(time);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        store.Accept(Report(a, 1, "1.0.0", replica: "gone"));
        store.Accept(Report(b, 1, "2.0.0", type: "matter", replica: "gone"));
        store.Accept(Report(New, 1, "2.0.0", replica: "kept"));
        store.TrackedKeyCount.Should().Be(3);

        store.Retain(["kept"], Liveness);
        time.Advance(Liveness * 2 - TimeSpan.FromMilliseconds(1));
        store.Retain(["kept"], Liveness);
        store.TrackedKeyCount.Should().Be(3, "the replica has been absent for less than two windows");

        time.Advance(TimeSpan.FromMilliseconds(1));
        store.Retain(["kept"], Liveness);

        store.TrackedKeyCount.Should().Be(1, "the map is back to the live replica's key");
        store.Read("gone", "zwave", a).Should().BeNull();
        store.Read("gone", "matter", b).Should().BeNull();
        store.Read("kept", "zwave", New).Should().NotBeNull();
    }

    [Fact]
    public void Back_to_back_census_reads_without_a_replica_forget_nothing()
    {
        var store = new ReplicaReportStore(new FakeTimeProvider());
        store.Accept(Report(New, 1, "2.0.0"));

        for (var read = 0; read < 10; read++)
        {
            store.Retain([], Liveness);
        }

        store.Read("replica-A", "zwave", New).Should().NotBeNull("the calls say nothing about how long it has been gone");
    }

    [Fact]
    public void A_live_replica_keeps_every_life_however_long_the_census_runs()
    {
        var time = new FakeTimeProvider();
        var store = new ReplicaReportStore(time);
        store.Accept(Report(Old, 1, "1.0.0"));
        store.Accept(Report(New, 1, "2.0.0"));

        for (var read = 0; read < 10; read++)
        {
            store.Retain(["replica-A", "replica-B"], Liveness);
            time.Advance(Liveness * 3);
        }

        store.Read("replica-A", "zwave", Old)!.Version.Should().Be("1.0.0");
        store.Read("replica-A", "zwave", New)!.Version.Should().Be("2.0.0");
    }

    [Fact]
    public void Reappearing_in_the_census_restarts_the_absence_clock()
    {
        var time = new FakeTimeProvider();
        var store = new ReplicaReportStore(time);
        store.Accept(Report(New, 1, "2.0.0"));

        store.Retain([], Liveness);
        time.Advance(Liveness * 1.5);
        store.Retain(["replica-A"], Liveness);
        time.Advance(Liveness * 1.5);
        store.Retain([], Liveness);
        time.Advance(Liveness * 1.5);
        store.Retain([], Liveness);

        store.Read("replica-A", "zwave", New).Should().NotBeNull("a late heartbeat must not cost a live peer its history");
    }
}
