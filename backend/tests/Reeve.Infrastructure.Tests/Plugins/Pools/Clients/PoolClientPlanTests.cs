using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientPlanTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    private static HeldClient Held(string fingerprint, bool usable = true, int daysLeft = 300, int authorityDaysLeft = 3000) => new(fingerprint, Now.AddDays(daysLeft), Now.AddDays(authorityDaysLeft), usable);

    private static IReadOnlyList<PoolClientStep> Plan(Dictionary<string, string> wanted, Dictionary<string, HeldClient> held) =>
        PoolClientPlan.Of(wanted, held, Now, RenewBefore);

    [Fact]
    public void A_pool_without_a_client_gets_one_with_its_fingerprint()
    {
        Plan(new() { ["garage"] = "f1" }, []).Should().Equal(new PoolClientStep.Create("garage", "f1"));
    }

    [Fact]
    public void A_pool_that_is_gone_loses_its_client()
    {
        Plan([], new() { ["garage"] = Held("f1") }).Should().Equal(new PoolClientStep.Remove("garage"));
    }

    [Fact]
    public void A_rotated_token_creates_a_client_with_the_new_fingerprint_over_the_old_one()
    {
        Plan(new() { ["garage"] = "f2" }, new() { ["garage"] = Held("f1") }).Should().Equal(new PoolClientStep.Create("garage", "f2"));
    }

    [Fact]
    public void A_pool_whose_client_is_usable_with_the_current_fingerprint_needs_no_step()
    {
        Plan(new() { ["garage"] = "f1" }, new() { ["garage"] = Held("f1") }).Should().BeEmpty();
    }

    [Fact]
    public void A_client_that_failed_to_be_created_is_created_again()
    {
        Plan(new() { ["garage"] = "f1" }, new() { ["garage"] = Held("f1", usable: false) }).Should().Equal(new PoolClientStep.Create("garage", "f1"));
    }

    [Fact]
    public void A_client_whose_certificate_ends_within_the_renewal_margin_is_created_again_and_one_outside_it_is_not()
    {
        Plan(new() { ["garage"] = "f1" }, new() { ["garage"] = Held("f1", daysLeft: 29) }).Should().Equal(new PoolClientStep.Create("garage", "f1"));
        Plan(new() { ["garage"] = "f1" }, new() { ["garage"] = Held("f1", daysLeft: 31) }).Should().BeEmpty();
    }

    [Fact]
    public void A_certificate_that_already_ends_with_the_authority_is_not_renewed()
    {
        Plan(new() { ["garage"] = "f1" }, new() { ["garage"] = Held("f1", daysLeft: 10, authorityDaysLeft: 10) }).Should().BeEmpty();
    }

    [Fact]
    public void Several_pools_are_planned_together_in_a_stable_order_with_removals_first()
    {
        var steps = Plan(
            new() { ["edge"] = "e1", ["garage"] = "g2", ["attic"] = "a1" },
            new() { ["garage"] = Held("g1"), ["attic"] = Held("a1"), ["cellar"] = Held("c1") });

        steps.Should().Equal(
            new PoolClientStep.Remove("cellar"),
            new PoolClientStep.Create("edge", "e1"),
            new PoolClientStep.Create("garage", "g2"));
    }
}
