using AwesomeAssertions;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotFleetEvaluationTests
{
    private const string Feature = "snapshot-test";

    private static readonly string X = new('a', 64);
    private static readonly string Y = new('b', 64);
    private static readonly string Z = new('c', 64);
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 8, 0, 0, TimeSpan.Zero);

    private static ReplicaStatusReport Report(string replica, IReadOnlyList<DeclaredSnapshotStatus>? declared) => new(
        replica, "8.13.0", DateTimeOffset.UnixEpoch, false, null, true, [], [], true, [], null, null, DateTimeOffset.UnixEpoch, [], null, null, null, declared);

    private static DeclaredSnapshotStatus Declares(string? sha, string? error = null) => new(Feature, sha, error, []);

    private static AppliedSnapshotHead Head(string? active = null, string? releasedBy = null, TimeSpan? releasedAgo = null) => new(
        Feature, active is null ? null : 1, active, 1, null, null, null, null, active is null ? null : 1, null, null,
        releasedBy, releasedAgo is { } ago ? Now - ago : null);

    private static AppliedSnapshotFleetEvaluation Evaluate(AppliedSnapshotHead? head, params (string Replica, ReplicaStatusReport? Report)[] replicas) =>
        EvaluateWithLeases(head, [], replicas);

    private static AppliedSnapshotFleetEvaluation EvaluateWithLeases(
        AppliedSnapshotHead? head, string[] leaseLive, params (string Replica, ReplicaStatusReport? Report)[] replicas) =>
        AppliedSnapshotFleet.Evaluate(
            Feature, ViewOf(head, replicas.Select(item => item.Replica).ToArray(),
                replicas.Where(item => item.Report is not null).ToDictionary(item => item.Replica, item => item.Report!), leaseLive));

    private static AppliedSnapshotFleetView ViewOf(
        AppliedSnapshotHead? head, string[] running, IReadOnlyDictionary<string, ReplicaStatusReport> reports, string[] leaseLive) =>
        new(head, ReplicaRoster.Compose(
            "r1", true, [], running.Select(id => new ReplicaMember(id, "8.13.0", DateTimeOffset.UnixEpoch)).ToArray(), reports,
            DateTimeOffset.UnixEpoch, TimeSpan.FromHours(1), leaseLive.ToHashSet(StringComparer.Ordinal)));

    private static AppliedSnapshotFleetEvaluation EvaluateAgreeing(
        AppliedSnapshotHead? head, string[] agreeing, string[] leaseLive, params (string Replica, ReplicaStatusReport? Report)[] replicas) =>
        AppliedSnapshotFleet.Evaluate(
            Feature, new AppliedSnapshotFleetView(head, ReplicaRoster.Compose(
                "r1", true, [], replicas.Select(item => new ReplicaMember(item.Replica, "8.13.0", DateTimeOffset.UnixEpoch)).ToArray(),
                replicas.Where(item => item.Report is not null).ToDictionary(item => item.Replica, item => item.Report!),
                DateTimeOffset.UnixEpoch, TimeSpan.FromHours(1), leaseLive.ToHashSet(StringComparer.Ordinal), agreeing.ToHashSet(StringComparer.Ordinal))));

    private static (string Replica, ReplicaStatusReport? Report) Replica(string name, string? sha) => (name, Report(name, sha is null ? [] : [Declares(sha)]));

    [Fact]
    public void A_fleet_that_agrees_on_a_declaration_that_is_not_active_agrees_on_it_and_it_is_the_one_that_waits()
    {
        var result = Evaluate(Head(X), Replica("r1", Y), Replica("r2", Y));

        result.AgreedSha.Should().Be(Y);
        result.Blocker.Should().BeNull();
        result.PendingSha.Should().Be(Y);
    }

    [Fact]
    public void A_fleet_that_agrees_on_the_active_declaration_has_nothing_pending()
    {
        var result = Evaluate(Head(X), Replica("r1", X), Replica("r2", X));

        result.AgreedSha.Should().Be(X);
        result.PendingSha.Should().BeNull();
    }

    [Fact]
    public void A_split_fleet_holds_the_declaration_that_is_not_active_as_the_one_that_waits()
    {
        var result = Evaluate(Head(X), Replica("r1", X), Replica("r2", X), Replica("r3", Y));

        result.AgreedSha.Should().BeNull();
        result.Blocker.Should().Contain("r3");
        result.PendingSha.Should().Be(Y);
    }

    [Theory]
    [InlineData("r1", "r2", "r3")]
    [InlineData("r3", "r2", "r1")]
    [InlineData("r2", "r3", "r1")]
    public void The_declaration_that_waits_does_not_depend_on_the_order_in_which_the_replicas_are_listed(string first, string second, string third)
    {
        var declared = new Dictionary<string, string> { ["r1"] = Y, ["r2"] = X, ["r3"] = Z };

        var result = Evaluate(Head(X), Replica(first, declared[first]), Replica(second, declared[second]), Replica(third, declared[third]));

        result.PendingSha.Should().Be(Y, "y and z are each declared once, and y sorts first");
    }

    [Fact]
    public void The_declaration_that_waits_is_the_one_most_replicas_declare()
    {
        var result = Evaluate(Head(X), Replica("r1", X), Replica("r2", Y), Replica("r3", Z), Replica("r4", Z));

        result.PendingSha.Should().Be(Z);
    }

    [Fact]
    public void The_declaration_that_waits_is_the_same_whichever_replica_has_the_executor()
    {
        var one = Evaluate(Head(X), Replica("r1", Y), Replica("r2", X));
        var other = Evaluate(Head(X), Replica("r1", X), Replica("r2", Y));

        other.PendingSha.Should().Be(one.PendingSha);
        other.Blocker.Should().NotBeNull();
    }

    [Fact]
    public void A_replica_without_a_declaration_blocks_while_the_others_declare_something_that_is_not_active()
    {
        var result = Evaluate(Head(X), Replica("r1", null), Replica("r2", Y), Replica("r3", Y));

        result.AgreedSha.Should().BeNull();
        result.Blocker.Should().Contain("r1").And.Contain("does not declare");
        result.PendingSha.Should().Be(Y);
    }

    [Fact]
    public void A_fleet_that_declares_nothing_that_is_not_active_has_nothing_pending_even_when_a_replica_blocks()
    {
        var result = Evaluate(Head(X), Replica("r1", X), ("r2", null));

        result.Blocker.Should().Contain("r2");
        result.PendingSha.Should().BeNull();
    }

    [Fact]
    public void A_feature_nobody_has_applied_holds_what_the_fleet_declares_as_the_one_that_waits()
    {
        var result = Evaluate(null, Replica("r1", X), Replica("r2", X));

        result.AgreedSha.Should().Be(X);
        result.PendingSha.Should().Be(X);
    }

    [Fact]
    public void A_replica_that_released_the_feature_blocks_while_its_lease_is_live_and_it_is_not_in_the_roster()
    {
        var result = EvaluateWithLeases(Head(null, "r2", TimeSpan.FromDays(3)), ["r2"], Replica("r1", X));

        result.AgreedSha.Should().BeNull();
        result.Blocker.Should().Contain("r2").And.Contain("rejoined");
        result.PendingSha.Should().Be(X);
    }

    [Fact]
    public void A_replica_that_released_the_feature_blocks_by_its_lease_however_long_ago_it_released()
    {
        var recent = EvaluateWithLeases(Head(null, "r2", TimeSpan.FromSeconds(5)), ["r2"], Replica("r1", X));
        var old = EvaluateWithLeases(Head(null, "r2", TimeSpan.FromDays(30)), ["r2"], Replica("r1", X));

        recent.AgreedSha.Should().BeNull();
        old.AgreedSha.Should().BeNull();
    }

    [Fact]
    public void A_replica_that_released_the_feature_and_is_in_the_roster_with_the_section_agrees_like_any_replica()
    {
        var result = EvaluateWithLeases(Head(null, "r2", TimeSpan.FromMinutes(5)), ["r2"], Replica("r1", X), Replica("r2", X));

        result.AgreedSha.Should().Be(X);
        result.Blocker.Should().BeNull();
    }

    [Fact]
    public void A_replica_that_released_the_feature_and_is_not_running_is_not_agreed_with_from_a_report_it_left_behind()
    {
        var reports = new Dictionary<string, ReplicaStatusReport>
        {
            ["r1"] = Report("r1", [Declares(X)]),
            ["r2"] = Report("r2", [Declares(X)]),
        };

        var result = AppliedSnapshotFleet.Evaluate(Feature, ViewOf(Head(null, "r2", TimeSpan.FromMinutes(5)), ["r1"], reports, ["r2"]));

        result.AgreedSha.Should().BeNull();
        result.Blocker.Should().Contain("r2");
    }

    [Fact]
    public void A_replica_that_released_the_feature_and_whose_lease_is_gone_blocks_nothing_at_once()
    {
        var result = EvaluateWithLeases(Head(null, "r2", TimeSpan.FromSeconds(5)), [], Replica("r1", X));

        result.AgreedSha.Should().Be(X);
        result.Blocker.Should().BeNull();
    }

    [Fact]
    public void The_lease_of_a_replica_that_did_not_release_the_feature_blocks_nothing()
    {
        var result = EvaluateWithLeases(Head(null, "r2", TimeSpan.FromMinutes(5)), ["r3"], Replica("r1", X));

        result.AgreedSha.Should().Be(X);
    }

    [Fact]
    public void A_replica_that_released_the_feature_and_is_back_without_the_section_blocks_as_any_replica_without_a_declaration()
    {
        var result = Evaluate(Head(null, "r2", TimeSpan.FromMinutes(20)), Replica("r1", X), Replica("r2", null));

        result.AgreedSha.Should().BeNull();
        result.Blocker.Should().Contain("r2").And.Contain("does not declare");
        result.PendingSha.Should().Be(X);
    }

    [Fact]
    public void A_replica_that_released_the_feature_and_is_back_with_the_section_agrees()
    {
        var result = Evaluate(Head(null, "r2", TimeSpan.FromMinutes(20)), Replica("r1", X), Replica("r2", X));

        result.AgreedSha.Should().Be(X);
    }

    [Fact]
    public void An_empty_roster_agrees_on_nothing_and_holds_nothing()
    {
        var result = Evaluate(Head(X));

        result.AgreedSha.Should().BeNull();
        result.Blocker.Should().NotBeNullOrEmpty();
        result.PendingSha.Should().BeNull();
    }

    [Fact]
    public void The_declaration_shown_for_a_feature_is_one_whichever_replica_answers_the_request()
    {
        var reports = new Dictionary<string, ReplicaStatusReport>
        {
            ["r1"] = Report("r1", [Declares(Y)]),
            ["r2"] = Report("r2", [Declares(Z)]),
            ["r3"] = Report("r3", [Declares(Z)]),
        };

        var seen = AppliedSnapshotFleet.DeclaredSha(Feature, ["r3", "r1", "r2"], reports);

        seen.Should().Be(Z);
        AppliedSnapshotFleet.DeclaredSha(Feature, ["r1", "r2", "r3"], reports).Should().Be(seen);
    }

    [Fact]
    public void A_feature_no_replica_declares_shows_no_declaration()
    {
        AppliedSnapshotFleet.DeclaredSha(Feature, ["r1"], new Dictionary<string, ReplicaStatusReport> { ["r1"] = Report("r1", []) }).Should().BeNull();
    }

    [Fact]
    public void A_fenced_ghost_within_the_grace_still_blocks_with_no_status_report()
    {
        var result = EvaluateAgreeing(Head(X), ["r1", "r2", "ghost"], [], Replica("r1", X), Replica("r2", X), ("ghost", null));

        result.AgreedSha.Should().BeNull();
        result.Blocker.Should().Contain("ghost").And.Contain("has no status report yet");
    }

    [Fact]
    public void A_fenced_ghost_past_the_grace_no_longer_blocks_and_the_others_agree()
    {
        var result = EvaluateAgreeing(Head(X), ["r1", "r2"], [], Replica("r1", Y), Replica("r2", Y), ("ghost", null));

        result.AgreedSha.Should().Be(Y);
        result.Blocker.Should().BeNull();
        result.PendingSha.Should().Be(Y);
    }

    [Fact]
    public void A_returning_id_with_a_different_declaration_blocks_as_before()
    {
        var result = EvaluateAgreeing(Head(X), ["r1", "r2", "ghost"], [], Replica("r1", Y), Replica("r2", Y), Replica("ghost", Z));

        result.AgreedSha.Should().BeNull();
        result.Blocker.Should().Contain("ghost");
    }

    [Fact]
    public void A_releaser_that_is_an_old_fenced_row_does_not_block_agreement()
    {
        var result = EvaluateAgreeing(Head(null, "ghost", TimeSpan.FromMinutes(20)), ["r1"], [], Replica("r1", X), ("ghost", null));

        result.Blocker.Should().BeNull();
        result.AgreedSha.Should().Be(X);
    }
}
