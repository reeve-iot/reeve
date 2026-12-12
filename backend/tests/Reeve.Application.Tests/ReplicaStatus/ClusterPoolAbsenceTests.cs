using AwesomeAssertions;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Application.Tests.ReplicaStatus;

public sealed class ClusterPoolAbsenceTests
{
    private const string Self = "reeve-0";
    private const string Peer = "reeve-1";
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    private static readonly DateTimeOffset PastWindow = Start + Window + TimeSpan.FromSeconds(1);

    private static ReplicaStatusReport Report(string replica, params string[] hosted) =>
        new(replica, "1.0.0", Start, false, null, true, [], [], true, [], 0, Start, Start, [],
            HostedPools: [.. hosted.Select(pool => new HostedPoolStatus(pool, Guid.NewGuid(), Start, "1.0.0", []))]);

    private static ReplicaRoster Roster(bool clustered, string[] counted, params ReplicaStatusReport[] reports) =>
        ReplicaRoster.Compose(
            Self, clustered, [new ReplicaBootStateRow(Self, 0, Start, null, null), new ReplicaBootStateRow(Peer, 0, Start, null, null)],
            [new ReplicaMember(Self, "1.0.0", Start), new ReplicaMember(Peer, "1.0.0", Start)],
            reports.ToDictionary(report => report.ReplicaId, StringComparer.Ordinal), PastWindow, TimeSpan.FromHours(24),
            hostCounted: counted.ToHashSet(StringComparer.Ordinal));

    private static PoolAlertFacts Facts(DateTimeOffset? readerStart = null, string[]? hostedHere = null, params ConnectingPoolFact[] pools) =>
        new(pools, (hostedHere ?? []).ToHashSet(StringComparer.Ordinal), readerStart ?? Start, Window);

    private static ConnectingPoolFact Pool(string id, DateTimeOffset? created = null, int required = 1, int waiting = 0) =>
        new(id, created, required, waiting);

    [Fact]
    public void A_pool_no_counted_replica_hosts_is_away_once_the_first_dial_window_has_passed()
    {
        var roster = Roster(true, [Peer], Report(Peer, "attic"));

        var away = ClusterPoolAbsence.Of(Facts(pools: [Pool("garage", waiting: 2), Pool("attic")]), roster, PastWindow);

        away.Should().Equal(new AwayPool("garage", 1, 2));
    }

    [Fact]
    public void A_pool_is_not_away_within_the_first_dial_window_of_the_reading_process()
    {
        var roster = Roster(true, [Peer], Report(Peer));

        ClusterPoolAbsence.Of(Facts(pools: [Pool("garage")]), roster, Start + Window - TimeSpan.FromSeconds(1)).Should().BeEmpty();
    }

    [Fact]
    public void A_pool_created_after_the_reading_process_started_counts_its_window_from_its_creation()
    {
        var roster = Roster(true, [Peer], Report(Peer));
        var created = PastWindow - TimeSpan.FromSeconds(30);

        ClusterPoolAbsence.Of(Facts(pools: [Pool("garage", created)]), roster, PastWindow).Should().BeEmpty();
        ClusterPoolAbsence.Of(Facts(pools: [Pool("garage", created)]), roster, created + Window).Should().ContainSingle();
    }

    [Fact]
    public void A_pool_created_before_the_reading_process_started_counts_its_window_from_the_start()
    {
        var roster = Roster(true, [Peer], Report(Peer));

        ClusterPoolAbsence.Of(Facts(Start + TimeSpan.FromMinutes(10), pools: [Pool("garage", Start)]), roster, Start + TimeSpan.FromMinutes(11))
            .Should().BeEmpty();
    }

    [Fact]
    public void A_reading_process_that_has_not_finished_starting_has_no_pool_away()
    {
        var roster = Roster(true, [Peer], Report(Peer));
        var facts = new PoolAlertFacts([Pool("garage")], new HashSet<string>(), null, Window);

        ClusterPoolAbsence.Of(facts, roster, PastWindow).Should().BeEmpty();
    }

    [Fact]
    public void A_pool_the_reading_replica_hosts_is_not_away_whatever_its_own_report_says()
    {
        var roster = Roster(true, [Peer], Report(Self), Report(Peer));

        ClusterPoolAbsence.Of(Facts(hostedHere: ["garage"], pools: [Pool("garage")]), roster, PastWindow).Should().BeEmpty();
    }

    [Fact]
    public void The_report_of_the_reading_replica_is_not_read()
    {
        var roster = Roster(true, [Self, Peer], Report(Self, "garage"), Report(Peer));

        ClusterPoolAbsence.Of(Facts(pools: [Pool("garage")]), roster, PastWindow).Should().ContainSingle();
    }

    [Fact]
    public void A_replica_that_is_not_counted_does_not_host_what_its_report_lists()
    {
        var roster = Roster(true, [], Report(Peer, "garage"));

        ClusterPoolAbsence.Of(Facts(pools: [Pool("garage")]), roster, PastWindow).Should().ContainSingle();
    }

    [Fact]
    public void A_pool_that_requires_no_process_is_away_with_its_count_so_that_the_alert_can_skip_it()
    {
        var roster = Roster(true, [Peer], Report(Peer));

        ClusterPoolAbsence.Of(Facts(pools: [Pool("garage", required: 0)]), roster, PastWindow)
            .Should().Equal(new AwayPool("garage", 0, 0));
    }

    [Fact]
    public void An_unclustered_roster_has_no_pool_away()
    {
        var roster = Roster(false, [], Report(Self));

        ClusterPoolAbsence.Of(Facts(pools: [Pool("garage")]), roster, PastWindow).Should().BeEmpty();
    }
}
