using AwesomeAssertions;
using Reeve.PluginHost.Envelope;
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
}
