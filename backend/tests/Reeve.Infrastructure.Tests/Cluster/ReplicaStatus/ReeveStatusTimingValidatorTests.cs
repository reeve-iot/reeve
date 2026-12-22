using AwesomeAssertions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.ReplicaStatus;

public sealed class ReeveStatusTimingValidatorTests
{
    [Fact]
    public void The_library_default_report_interval_is_accepted() =>
        new ReeveStatusTimingValidator().Validate(null, new ClusterOptions()).Succeeded.Should().BeTrue();

    [Theory]
    [InlineData(22.5, true)]
    [InlineData(23, false)]
    [InlineData(60, false)]
    [InlineData(3, true)]
    [InlineData(2.5, false)]
    [InlineData(1, false)]
    public void Two_reports_must_fit_before_a_section_goes_stale_and_each_section_must_be_collectable_within_one(double seconds, bool accepted)
    {
        var result = new ReeveStatusTimingValidator().Validate(null, new ClusterOptions { StatusReportInterval = TimeSpan.FromSeconds(seconds) });

        result.Succeeded.Should().Be(accepted);
        if (!accepted)
        {
            result.FailureMessage.Should().Contain("Cluster:StatusReportInterval");
        }
    }

    [Theory]
    [InlineData(55, true)]
    [InlineData(3, true)]
    [InlineData(2, false)]
    [InlineData(1, false)]
    public void An_action_budget_must_leave_a_forwarded_plugin_call_at_least_a_second_past_the_ask_share(int seconds, bool accepted)
    {
        var result = new ReeveStatusTimingValidator().Validate(null, new ClusterOptions { ActionTimeBudget = TimeSpan.FromSeconds(seconds) });

        result.Succeeded.Should().Be(accepted);
        if (!accepted)
        {
            result.FailureMessage.Should().Contain("Cluster:ActionTimeBudget");
        }
    }
}
