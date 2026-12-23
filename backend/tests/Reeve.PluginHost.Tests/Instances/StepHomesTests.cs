using AwesomeAssertions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class StepHomesTests
{
    private const string Home = "replica-a";
    private const string Incarnation = "incarnation-1";

    [Fact]
    public void A_home_lent_for_an_unknown_binding_is_known_until_the_loan_ends()
    {
        var homes = new BindingHomes();
        var binding = Guid.NewGuid();

        var loan = homes.Lend(binding, Home, Incarnation);
        var during = homes.HomeKeyOf(binding);
        loan.Dispose();

        during.Should().Be((Home, Incarnation));
        homes.HomeKeyOf(binding).Should().BeNull();
    }

    [Fact]
    public void A_home_lent_for_a_binding_that_is_already_known_changes_nothing_and_outlives_the_loan()
    {
        var homes = new BindingHomes();
        var binding = Guid.NewGuid();
        homes.Remember(binding, "replica-b", "incarnation-2");

        var loan = homes.Lend(binding, Home, Incarnation);
        var during = homes.HomeKeyOf(binding);
        loan.Dispose();

        during.Should().Be(("replica-b", "incarnation-2"));
        homes.HomeKeyOf(binding).Should().Be(("replica-b", "incarnation-2"));
    }

    [Fact]
    public void Two_loans_of_one_binding_keep_its_home_until_the_second_ends()
    {
        var homes = new BindingHomes();
        var binding = Guid.NewGuid();

        var first = homes.Lend(binding, Home, Incarnation);
        var second = homes.Lend(binding, Home, Incarnation);
        first.Dispose();
        var afterFirst = homes.HomeKeyOf(binding);
        second.Dispose();

        afterFirst.Should().Be((Home, Incarnation));
        homes.HomeKeyOf(binding).Should().BeNull();
    }

    [Fact]
    public void A_loan_disposed_twice_returns_only_once()
    {
        var homes = new BindingHomes();
        var binding = Guid.NewGuid();
        var first = homes.Lend(binding, Home, Incarnation);
        var second = homes.Lend(binding, Home, Incarnation);

        first.Dispose();
        first.Dispose();

        homes.HomeKeyOf(binding).Should().Be((Home, Incarnation));
        second.Dispose();
        homes.HomeKeyOf(binding).Should().BeNull();
    }

    [Fact]
    public void A_home_remembered_during_a_loan_survives_the_end_of_the_loan()
    {
        var homes = new BindingHomes();
        var binding = Guid.NewGuid();
        var loan = homes.Lend(binding, Home, Incarnation);

        homes.Remember(binding, "replica-b", "incarnation-2");
        loan.Dispose();

        homes.HomeKeyOf(binding).Should().Be(("replica-b", "incarnation-2"));
        homes.HomeOf(binding).Should().Be("replica-b");
    }

    [Fact]
    public async Task Loans_taken_at_once_on_one_binding_register_one_home_that_lasts_until_the_last_ends()
    {
        var homes = new BindingHomes();
        var binding = Guid.NewGuid();
        using var start = new ManualResetEventSlim(false);

        var tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return homes.Lend(binding, Home, Incarnation);
        })).ToArray();
        start.Set();
        var loans = await Task.WhenAll(tasks);

        foreach (var loan in loans.SkipLast(1))
        {
            loan.Dispose();
        }

        homes.HomeKeyOf(binding).Should().Be((Home, Incarnation));
        loans[^1].Dispose();
        homes.HomeKeyOf(binding).Should().BeNull();
    }

    [Fact]
    public void The_newest_loan_of_a_binding_names_its_home()
    {
        var homes = new BindingHomes();
        var binding = Guid.NewGuid();

        using var first = homes.Lend(binding, "r1", "i1");
        using var second = homes.Lend(binding, "r2", "i2");

        homes.HomeKeyOf(binding).Should().Be(("r2", "i2"));
    }

    [Fact]
    public void A_lent_home_that_is_no_longer_live_is_lost_when_membership_settles()
    {
        var homes = new BindingHomes();
        var binding = Guid.NewGuid();
        using var loan = homes.Lend(binding, "r1", "i1");
        var lost = homes.LostOfBinding(binding);

        homes.Settle(new LiveReplicas(true, [new LiveReplica("r2", "i2", null, null!)]));

        lost.IsCancellationRequested.Should().BeTrue();
        homes.LostOfBinding(binding).IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void A_lent_home_that_is_no_longer_live_is_already_lost_for_whoever_asks_after_membership_settled()
    {
        var homes = new BindingHomes();
        var binding = Guid.NewGuid();
        using var loan = homes.Lend(binding, "r1", "i1");

        homes.Settle(new LiveReplicas(true, [new LiveReplica("r2", "i2", null, null!)]));

        homes.LostOfBinding(binding).IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_step_of_a_scope_with_a_home_knows_the_home_only_while_its_services_are_open()
    {
        var homes = new BindingHomes();
        await using var rig = await PoolRig.StartAsync(homes: homes);
        var binding = Guid.NewGuid();

        var step = rig.Host.OpenStepServices(Guid.NewGuid(), new StepScope(binding, Home, Incarnation, PoolRig.ScopeGrantOf("sha")));
        var during = homes.HomeKeyOf(binding);
        await step.DisposeAsync();

        during.Should().Be((Home, Incarnation));
        homes.HomeKeyOf(binding).Should().BeNull();
    }

    [Fact]
    public async Task A_step_of_a_binding_whose_home_this_silo_already_knows_leaves_that_home_after_the_step()
    {
        var homes = new BindingHomes();
        await using var rig = await PoolRig.StartAsync(homes: homes);
        var binding = Guid.NewGuid();
        homes.Remember(binding, Home, Incarnation);

        var step = rig.Host.OpenStepServices(Guid.NewGuid(), new StepScope(binding, Home, Incarnation, PoolRig.ScopeGrantOf("sha")));
        await step.DisposeAsync();

        homes.HomeKeyOf(binding).Should().Be((Home, Incarnation));
    }

    [Fact]
    public async Task A_step_of_a_scope_without_a_home_registers_none()
    {
        var homes = new BindingHomes();
        await using var rig = await PoolRig.StartAsync(homes: homes);
        var binding = Guid.NewGuid();

        var step = rig.Host.OpenStepServices(Guid.NewGuid(), new StepScope(binding, null, null, PoolRig.ScopeGrantOf("sha")));
        var during = homes.HomeKeyOf(binding);
        await step.DisposeAsync();

        during.Should().BeNull();
    }

    [Fact]
    public void Homes_nobody_uses_any_more_are_forgotten_once_they_have_left()
    {
        var homes = new BindingHomes();
        var binding = Guid.NewGuid();
        for (var number = 0; number < 100; number++)
        {
            using var loan = homes.Lend(binding, "invented-" + number, null);
            homes.LostOfBinding(binding);
        }

        var live = new LiveReplicas(true, [new LiveReplica(Home, Incarnation, null, null!)]);
        homes.Settle(live);
        homes.Settle(live);

        homes.TrackedHomes.Should().Be(0);
    }

    [Fact]
    public void Whoever_waits_for_the_loss_of_a_home_without_a_binding_is_told()
    {
        var homes = new BindingHomes();
        var live = new LiveReplicas(true, [new LiveReplica(Home, Incarnation, null, null!)]);
        var lost = homes.LostOf(Home, Incarnation);

        homes.Settle(live);
        lost.IsCancellationRequested.Should().BeFalse();
        homes.LostOf(Home, Incarnation).Should().Be(lost);
        homes.Settle(new LiveReplicas(true, []));

        lost.IsCancellationRequested.Should().BeTrue();
        homes.LostOf(Home, Incarnation).IsCancellationRequested.Should().BeTrue();
    }
}
