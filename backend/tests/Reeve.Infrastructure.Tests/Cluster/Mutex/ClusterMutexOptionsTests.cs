using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Mutex;

public sealed class ClusterMutexOptionsTests
{
    private static bool Accepts(double timeToLive, double renewInterval, double safetyMargin = 3)
    {
        var validator = new ClusterMutexOptionsValidator(Options.Create(new ClusterOptions { SafetyMargin = TimeSpan.FromSeconds(safetyMargin) }));
        var options = new ClusterMutexOptions { TimeToLive = TimeSpan.FromSeconds(timeToLive), RenewInterval = TimeSpan.FromSeconds(renewInterval) };
        return validator.Validate(null, options).Succeeded;
    }

    [Theory]
    [InlineData(30, 10, true)]
    [InlineData(30, 13.5, true)]
    [InlineData(30, 14, false)]
    [InlineData(30, 0, false)]
    [InlineData(5, 1, true)]
    [InlineData(3, 1, false)]
    [InlineData(30, -1, false)]
    public void Two_renewals_must_fit_before_the_validity_deadline(double timeToLive, double renewInterval, bool accepted) =>
        Accepts(timeToLive, renewInterval).Should().Be(accepted);

    [Fact]
    public void The_safety_margin_comes_from_the_cluster_options() =>
        Accepts(30, 10, safetyMargin: 12).Should().BeFalse("eighteen seconds of validity do not hold two renewals ten seconds apart");
}
