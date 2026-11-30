using AwesomeAssertions;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotFeatureConfigTests : IDisposable
{
    private readonly AppliedSnapshotHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static InstalledSnapshot Installed(object? record, params UnresolvedSnapshotReference[] unresolved) =>
        new(AppliedSnapshotTestFeature.Key, 3, new string('a', 64), record, unresolved, null);

    private void Serve(InstalledSnapshot installed) =>
        harness.View.State = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot> { [installed.Feature] = installed });

    private void Boot()
    {
        harness.Declare("""{ "Name": "declared" }""");
        harness.Boot();
    }

    [Fact]
    public void Before_the_first_activation_the_feature_answers_version_zero()
    {
        Boot();

        harness.Config.TryGet().Should().BeSameAs(AppliedSnapshotTestFeature.VersionZero);
    }

    [Fact]
    public void After_an_activation_the_feature_answers_the_installed_snapshot_not_the_declaration_or_version_zero()
    {
        Boot();
        var active = new AppliedSnapshotTestConfig { Name = "active", Limit = 9 };
        Serve(Installed(active));

        harness.Config.TryGet().Should().BeSameAs(active);
    }

    [Fact]
    public void A_snapshot_with_an_unresolved_reference_is_not_served_and_version_zero_does_not_stand_in()
    {
        Boot();
        Serve(Installed(null, new UnresolvedSnapshotReference("Token", "/run/secrets/token")));

        harness.Config.TryGet().Should().BeNull();
    }

    [Fact]
    public void A_replica_that_does_not_serve_answers_null()
    {
        Boot();
        harness.View.State = null;

        harness.Config.TryGet().Should().BeNull();
    }

    [Fact]
    public void Another_features_snapshot_is_not_this_features_answer()
    {
        Boot();
        harness.View.State = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>
        {
            ["other"] = Installed(new AppliedSnapshotTestConfig { Name = "other" }) with { Feature = "other" },
        });

        harness.Config.TryGet().Should().BeSameAs(AppliedSnapshotTestFeature.VersionZero);
    }

    [Fact]
    public void An_unmanaged_feature_ignores_a_snapshot_that_is_still_in_the_database()
    {
        harness.Boot();
        Serve(Installed(new AppliedSnapshotTestConfig { Name = "active", Limit = 9 }));

        harness.Config.IsManaged.Should().BeFalse();
        harness.Config.TryGet().Should().BeSameAs(AppliedSnapshotTestFeature.VersionZero);
    }
}
