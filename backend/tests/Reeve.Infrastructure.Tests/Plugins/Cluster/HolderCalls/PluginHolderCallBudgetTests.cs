using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.Infrastructure.Workloads.Gateway;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls;

public sealed class PluginHolderCallBudgetTests
{
    private static PluginHolderCallBudget Budget(int commandTimeoutSeconds, int? actionBudgetSeconds) => new(
        Options.Create(new WorkloadGatewayOptions { CommandTimeoutSeconds = commandTimeoutSeconds }),
        Options.Create(new ClusterOptions { ActionTimeBudget = actionBudgetSeconds is { } s ? TimeSpan.FromSeconds(s) : null }));

    [Theory]
    [InlineData(30, 55)]
    [InlineData(53, 55)]
    [InlineData(54, 55)]
    [InlineData(300, 55)]
    [InlineData(300, 120)]
    public void A_forward_and_its_ask_share_fit_inside_the_action_budget_whatever_the_command_timeout(int commandTimeoutSeconds, int actionBudgetSeconds)
    {
        var budget = Budget(commandTimeoutSeconds, actionBudgetSeconds);

        (budget.Answer + ClusterAskReplicaRequestRelay.AskShare).Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(actionBudgetSeconds));
        budget.Answer.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(commandTimeoutSeconds));
        budget.Take.Should().BeLessThanOrEqualTo(budget.Answer);
    }

    [Theory]
    [InlineData(30, 55)]
    [InlineData(5, 55)]
    [InlineData(300, null)]
    public void A_command_timeout_that_fits_is_the_forward_budget(int commandTimeoutSeconds, int? actionBudgetSeconds)
    {
        Budget(commandTimeoutSeconds, actionBudgetSeconds).Answer.Should().Be(TimeSpan.FromSeconds(commandTimeoutSeconds));
    }
}
