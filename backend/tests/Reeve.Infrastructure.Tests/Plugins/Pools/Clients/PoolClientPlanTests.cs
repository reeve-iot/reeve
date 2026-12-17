using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientPlanTests
{
    [Fact]
    public void A_pool_without_a_client_gets_one_with_its_fingerprint()
    {
        var steps = PoolClientPlan.Of(new Dictionary<string, string> { ["garage"] = "f1" }, new Dictionary<string, string>());

        steps.Should().Equal(new PoolClientStep.Create("garage", "f1"));
    }

    [Fact]
    public void A_pool_that_is_gone_loses_its_client()
    {
        var steps = PoolClientPlan.Of(new Dictionary<string, string>(), new Dictionary<string, string> { ["garage"] = "f1" });

        steps.Should().Equal(new PoolClientStep.Remove("garage"));
    }

    [Fact]
    public void A_rotated_token_replaces_the_client_built_with_the_old_fingerprint()
    {
        var steps = PoolClientPlan.Of(new Dictionary<string, string> { ["garage"] = "f2" }, new Dictionary<string, string> { ["garage"] = "f1" });

        steps.Should().Equal(new PoolClientStep.Replace("garage", "f2"));
    }

    [Fact]
    public void A_pool_whose_client_already_has_the_current_fingerprint_needs_no_step()
    {
        var steps = PoolClientPlan.Of(new Dictionary<string, string> { ["garage"] = "f1" }, new Dictionary<string, string> { ["garage"] = "f1" });

        steps.Should().BeEmpty();
    }

    [Fact]
    public void Several_pools_are_planned_together_in_a_stable_order_with_removals_first()
    {
        var steps = PoolClientPlan.Of(
            new Dictionary<string, string> { ["edge"] = "e1", ["garage"] = "g2", ["attic"] = "a1" },
            new Dictionary<string, string> { ["garage"] = "g1", ["attic"] = "a1", ["cellar"] = "c1" });

        steps.Should().Equal(
            new PoolClientStep.Remove("cellar"),
            new PoolClientStep.Create("edge", "e1"),
            new PoolClientStep.Replace("garage", "g2"));
    }
}
