using AwesomeAssertions;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotCapabilityTests
{
    [Fact]
    public void The_executor_runs_only_where_the_capability_is_advertised()
    {
        var eligibility = AppliedSnapshotExecutor.Eligibility;

        eligibility.IsEligible([AppliedSnapshotCapability.Name]).Should().BeTrue();
        eligibility.IsEligible([]).Should().BeFalse("a build that does not know applied snapshots must not own the unit");
    }

    [Fact]
    public void The_executor_does_not_run_in_safe_mode()
    {
        AppliedSnapshotExecutor.Eligibility.IsEligible([AppliedSnapshotCapability.Name, SafeModeCapability.Name]).Should().BeFalse();
    }
}
