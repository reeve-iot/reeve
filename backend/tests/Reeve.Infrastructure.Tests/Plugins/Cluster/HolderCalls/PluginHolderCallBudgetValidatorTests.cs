using AwesomeAssertions;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls;

public sealed class PluginHolderCallBudgetValidatorTests
{
    [Fact]
    public void The_library_defaults_are_accepted() =>
        new PluginHolderCallBudgetValidator().Validate(null, new ClusterOptions()).Succeeded.Should().BeTrue();

    [Theory]
    [InlineData(55, true)]
    [InlineData(3, true)]
    [InlineData(2, false)]
    [InlineData(1, false)]
    public void An_action_budget_must_leave_a_forwarded_plugin_call_at_least_a_second_past_the_ask_share(int seconds, bool accepted)
    {
        var result = new PluginHolderCallBudgetValidator().Validate(null, new ClusterOptions { ActionTimeBudget = TimeSpan.FromSeconds(seconds) });

        result.Succeeded.Should().Be(accepted);
        if (!accepted)
        {
            result.FailureMessage.Should().Contain("Cluster:ActionTimeBudget");
        }
    }
}
