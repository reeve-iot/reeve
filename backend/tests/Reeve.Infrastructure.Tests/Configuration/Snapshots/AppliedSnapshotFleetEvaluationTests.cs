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
        AppliedSnapshotFleet.Evaluate(Feature, new AppliedSnapshotFleetView(head, new Fleet(
            [.. replicas.Select(item => new FleetReplica(item.Replica, "8.13.0", "127.0.0.1", DateTimeOffset.UnixEpoch, false, item.Report))])));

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
    public void A_replica_that_released_the_feature_and_left_the_fleet_blocks_nothing_at_once()
    {
        var result = Evaluate(Head(null, "r2", TimeSpan.FromSeconds(5)), Replica("r1", X));

        result.AgreedSha.Should().Be(X);
        result.Blocker.Should().BeNull();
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
    public void An_empty_fleet_agrees_on_nothing_and_holds_nothing()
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
    public void A_replica_that_does_not_answer_blocks_with_no_status_report()
    {
        var result = Evaluate(Head(X), Replica("r1", X), Replica("r2", X), ("r3", null));

        result.AgreedSha.Should().BeNull();
        result.Blocker.Should().Contain("r3").And.Contain("has no status report yet");
    }
}
