using AwesomeAssertions;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotAgreementTests
{
    private const string Feature = "snapshot-test";

    private static readonly string X = new('a', 64);
    private static readonly string Y = new('b', 64);

    private static ReplicaStatusReport Report(string replica, IReadOnlyList<DeclaredSnapshotStatus>? declared) => new(
        replica, "8.13.0", DateTimeOffset.UnixEpoch, false, null, true, [], [], true, [], null, null, DateTimeOffset.UnixEpoch, [], null, null, null, declared);

    private static DeclaredSnapshotStatus Declares(string? sha, string? error = null, params UnresolvedSnapshotReference[] unresolved) =>
        new(Feature, sha, error, unresolved);

    private static AppliedSnapshotAgreementResult Evaluate(params (string Replica, ReplicaStatusReport? Report)[] replicas) =>
        AppliedSnapshotAgreement.Evaluate(
            Feature, replicas.Select(item => item.Replica).ToArray(),
            replicas.Where(item => item.Report is not null).ToDictionary(item => item.Replica, item => item.Report!));

    [Fact]
    public void Every_replica_reporting_the_same_sha_agrees_on_it()
    {
        var result = Evaluate(("r1", Report("r1", [Declares(X)])), ("r2", Report("r2", [Declares(X)])), ("r3", Report("r3", [Declares(X)])));

        result.Sha.Should().Be(X);
        result.Blocker.Should().BeNull();
    }

    [Fact]
    public void Two_replicas_on_x_and_one_on_y_agree_on_nothing_and_the_reason_names_each_replica_and_sha()
    {
        var result = Evaluate(("r1", Report("r1", [Declares(X)])), ("r2", Report("r2", [Declares(X)])), ("r3", Report("r3", [Declares(Y)])));

        result.Sha.Should().BeNull();
        result.Blocker.Should().Contain("r1").And.Contain("r2").And.Contain("r3").And.Contain(X[..12]).And.Contain(Y[..12]);
    }

    [Fact]
    public void A_running_replica_without_a_report_blocks_and_is_named()
    {
        var result = Evaluate(("r1", Report("r1", [Declares(X)])), ("r2", null));

        result.Sha.Should().BeNull();
        result.Blocker.Should().Contain("r2").And.Contain("no status report");
    }

    [Fact]
    public void A_replica_that_reports_no_declarations_blocks_and_is_named()
    {
        var result = Evaluate(("r1", Report("r1", [Declares(X)])), ("r2", Report("r2", null)));

        result.Sha.Should().BeNull();
        result.Blocker.Should().Contain("r2").And.Contain("has not reported its declarations");
    }

    [Fact]
    public void A_replica_that_does_not_declare_the_feature_blocks_and_is_named()
    {
        var result = Evaluate(("r1", Report("r1", [Declares(X)])), ("r2", Report("r2", [])));

        result.Sha.Should().BeNull();
        result.Blocker.Should().Contain("r2").And.Contain("does not declare");
    }

    [Fact]
    public void A_replica_with_a_declaration_error_blocks_and_the_reason_carries_the_error()
    {
        var result = Evaluate(("r1", Report("r1", [Declares(X)])), ("r2", Report("r2", [Declares(null, "Limit must be positive")])));

        result.Sha.Should().BeNull();
        result.Blocker.Should().Contain("r2").And.Contain("Limit must be positive");
    }

    [Fact]
    public void A_replica_with_an_unresolved_reference_blocks_and_the_reason_names_the_field_and_the_reference()
    {
        var result = Evaluate(("r1", Report("r1", [Declares(X)])),
            ("r2", Report("r2", [Declares(X, null, new UnresolvedSnapshotReference("Token", "vault:kv/app#token"))])));

        result.Sha.Should().BeNull();
        result.Blocker.Should().Contain("r2").And.Contain("Token").And.Contain("vault:kv/app#token");
    }

    [Fact]
    public void A_lone_replica_agrees_with_itself()
    {
        Evaluate(("r1", Report("r1", [Declares(X)]))).Sha.Should().Be(X);
    }

    [Fact]
    public void An_empty_roster_agrees_on_nothing()
    {
        var result = Evaluate();

        result.Sha.Should().BeNull();
        result.Blocker.Should().NotBeNullOrEmpty();
    }
}
