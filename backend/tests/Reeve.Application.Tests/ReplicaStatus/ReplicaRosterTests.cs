using AwesomeAssertions;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Application.Tests.ReplicaStatus;

public sealed class ReplicaRosterTests
{
    private const string Self = "reeve-0";
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromHours(24);

    private static ReplicaBootStateRow Row(string id, TimeSpan? silentFor = null, int failures = 0, TimeSpan? bootedAgo = null) =>
        new(id, failures, Now - (bootedAgo ?? TimeSpan.FromDays(99)), failures > 0 ? Now.AddDays(-1) : null, failures > 0 ? "boom" : null,
            silentFor is { } silent ? Now - silent : null);

    private static ReplicaMember Member(string id) => new(id, "5.6.0", Now);

    private static ReplicaStatusReport ReportOf(string id) =>
        new(id, "5.6.0", Now, false, null, true, [], [], true, [], 0, Now, Now, []);

    private static ReplicaRoster Roster(IReadOnlyList<ReplicaBootStateRow> rows, string[] members, string[]? reporting = null, bool clustered = true) =>
        ReplicaRoster.Compose(Self, clustered, rows, members.Select(Member).ToArray(),
            (reporting ?? members).ToDictionary(id => id, ReportOf), Now, Window);

    [Fact]
    public void Agreeing_defaults_to_the_running_members_when_clustered()
    {
        var roster = Roster([Row(Self)], members: [Self, "reeve-1"]);

        roster.Agreeing.Should().BeEquivalentTo(roster.Running);
    }

    [Fact]
    public void Agreeing_is_the_given_subset_of_the_running_members_when_clustered()
    {
        var roster = ReplicaRoster.Compose(Self, true, [Row(Self)], [Member(Self), Member("reeve-1")],
            new Dictionary<string, ReplicaStatusReport>(), Now, Window, agreeing: new HashSet<string> { Self });

        roster.Running.Should().BeEquivalentTo([Self, "reeve-1"]);
        roster.Agreeing.Should().BeEquivalentTo([Self]);
    }

    [Fact]
    public void A_single_node_agrees_as_itself_only()
    {
        var roster = ReplicaRoster.Compose(Self, false, [Row(Self)], [Member(Self), Member("reeve-1")],
            new Dictionary<string, ReplicaStatusReport>(), Now, Window, agreeing: new HashSet<string> { "reeve-1" });

        roster.Agreeing.Should().BeEquivalentTo([Self]);
        roster.Running.Should().BeEquivalentTo([Self]);
    }

    [Fact]
    public void A_running_member_with_no_boot_row_is_a_candidate_and_expected()
    {
        var roster = Roster([Row(Self)], members: [Self, "reeve-fenced"]);

        roster.Candidates.Should().Contain("reeve-fenced");
        roster.IsExpected("reeve-fenced").Should().BeTrue();
    }

    [Fact]
    public void A_running_member_that_reports_is_expected_and_nothing_is_missing()
    {
        var roster = Roster([Row(Self), Row("reeve-1")], members: [Self, "reeve-1"]);

        roster.IsExpected("reeve-1").Should().BeTrue();
        roster.Silent.Should().BeEmpty();
    }

    [Fact]
    public void A_running_member_without_a_fresh_report_is_missing()
    {
        var roster = Roster([Row(Self), Row("reeve-1")], members: [Self, "reeve-1"], reporting: [Self]);

        roster.Silent.Should().Equal("reeve-1");
    }

    [Fact]
    public void A_replica_that_left_ten_minutes_ago_is_still_expected_and_missing()
    {
        var roster = Roster([Row(Self), Row("reeve-1", silentFor: TimeSpan.FromMinutes(10))], members: [Self]);

        roster.IsExpected("reeve-1").Should().BeTrue();
        roster.LiveNow.Should().NotContain("reeve-1");
        roster.Silent.Should().Equal("reeve-1");
        roster.History.Should().BeEmpty();
    }

    [Fact]
    public void A_replica_last_seen_live_twenty_five_hours_ago_is_history_not_missing()
    {
        var roster = Roster([Row(Self), Row("reeve-1", silentFor: TimeSpan.FromHours(25))], members: [Self]);

        roster.IsExpected("reeve-1").Should().BeFalse();
        roster.History.Should().Equal("reeve-1");
        roster.Silent.Should().BeEmpty();
        roster.Candidates.Should().Contain("reeve-1");
    }

    [Fact]
    public void A_replica_that_booted_but_was_never_stamped_counts_as_seen_at_its_boot()
    {
        var roster = Roster([Row(Self), Row("reeve-1", bootedAgo: TimeSpan.FromSeconds(20))], members: [Self]);

        roster.Silent.Should().Equal("reeve-1");
    }

    [Fact]
    public void Dead_deployment_era_rows_with_no_stamp_are_history()
    {
        var roster = Roster([Row(Self), Row("reeve-backend-57bc65cf7-rfpdw"), Row("reeve-backend-f9dffb996-b2tsb", failures: 3)],
            members: [Self]);

        roster.Silent.Should().BeEmpty();
        roster.Expected.Should().BeEquivalentTo(Self);
        roster.History.Should().BeEquivalentTo("reeve-backend-57bc65cf7-rfpdw", "reeve-backend-f9dffb996-b2tsb");
        roster.BootRows.Should().HaveCount(3);
    }

    [Fact]
    public void A_failure_without_a_liveness_stamp_does_not_show_the_replica_was_alive()
    {
        var failingNow = new ReplicaBootStateRow("reeve-9", 5, Now.AddDays(-99), Now.AddMinutes(-1), "boom");

        var roster = Roster([Row(Self), failingNow], members: [Self]);

        roster.IsExpected("reeve-9").Should().BeFalse();
        ReplicaRoster.LastActivity(failingNow).Should().Be(Now.AddMinutes(-1));
        ReplicaRoster.LastSeenLive(failingNow).Should().Be(Now.AddDays(-99));
    }

    [Fact]
    public void A_running_member_with_no_boot_row_is_last_seen_at_its_sign_of_life_and_the_later_of_the_two_wins()
    {
        var member = Member("reeve-1");
        var oldRow = Row("reeve-1", silentFor: TimeSpan.FromDays(2));

        ReplicaRoster.LastSeenLive(null, member).Should().Be(Now);
        ReplicaRoster.LastSeenLive(oldRow, member).Should().Be(Now);
        ReplicaRoster.LastSeenLive(oldRow, null).Should().Be(Now.AddDays(-2));
        ReplicaRoster.LastSeenLive(null, null).Should().BeNull();
    }

    [Fact]
    public void A_single_node_expects_only_itself_however_many_containers_it_has_booted_as()
    {
        var roster = Roster([Row(Self), Row("old-container-1"), Row("old-container-2", silentFor: TimeSpan.FromMinutes(1))],
            members: ["mqtt-id"], reporting: [Self, "old-container-1"], clustered: false);

        roster.Expected.Should().BeEquivalentTo(Self);
        roster.Candidates.Should().BeEquivalentTo(Self);
        roster.BootRows.Select(row => row.ReplicaId).Should().BeEquivalentTo(Self);
        roster.Reports.Keys.Should().BeEquivalentTo(Self);
        roster.Silent.Should().BeEmpty();
    }

    [Fact]
    public void A_report_of_a_replica_that_is_not_a_candidate_is_not_kept()
    {
        var roster = Roster([Row(Self)], members: [Self], reporting: [Self, "reeve-gone"]);

        roster.Reports.Keys.Should().BeEquivalentTo(Self);
    }

    [Fact]
    public void A_history_row_whose_report_still_lives_shows_it_without_being_expected()
    {
        var roster = Roster([Row(Self), Row("reeve-1", silentFor: TimeSpan.FromHours(25))], members: [Self], reporting: [Self, "reeve-1"]);

        roster.IsExpected("reeve-1").Should().BeFalse();
        roster.Reports.Keys.Should().Contain("reeve-1");
        roster.Silent.Should().BeEmpty();
    }
}
