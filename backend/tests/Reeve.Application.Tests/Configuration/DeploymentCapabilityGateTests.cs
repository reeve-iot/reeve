using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Configuration;

namespace Reeve.Application.Tests.Configuration;

public sealed class DeploymentCapabilityGateTests
{
    private static readonly CapabilitySwitch Switch = CapabilitySwitches.CSharpScripting;

    private static IDeploymentCapabilities Deployment(bool on)
    {
        var capabilities = Substitute.For<IDeploymentCapabilities>();
        capabilities.IsOn(Switch).Returns(on);
        return capabilities;
    }

    [Fact]
    public void An_actor_is_refused_a_switched_off_capability_with_the_capability_and_its_setting()
    {
        var gate = () => Deployment(on: false).Ensure(Switch, CapabilityCaller.Actor, "Doing it is refused.");

        var refusal = gate.Should().Throw<CapabilitySwitchedOffException>().Which;
        refusal.Capability.Should().Be(Switch.Capability);
        refusal.Setting.Should().Be(Switch.Setting);
    }

    [Theory]
    [InlineData(CapabilityCaller.System, false)]
    [InlineData(CapabilityCaller.System, true)]
    [InlineData(CapabilityCaller.Actor, true)]
    public void A_system_caller_is_never_refused_and_an_actor_passes_a_capability_that_is_on(CapabilityCaller caller, bool on)
    {
        var gate = () => Deployment(on).Ensure(Switch, caller, "Doing it is refused.");

        gate.Should().NotThrow();
    }
}
