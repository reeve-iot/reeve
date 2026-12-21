using AwesomeAssertions;
using NSubstitute;
using Orleans;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendClusterGateTests
{
    private readonly IGrainFactory grains = Substitute.For<IGrainFactory>();

    [Fact]
    public void A_gate_that_has_no_silo_yet_is_starting_and_refuses_the_grain_factory_with_the_named_exception()
    {
        var gate = new BackendClusterGate(new SafeModeState(false, null));

        gate.Status.State.Should().Be(BackendSiloState.Starting);
        var read = () => gate.Grains;
        read.Should().Throw<WorkflowHostStartingException>().WithMessage("*starting*");
    }

    [Fact]
    public void Once_the_silo_is_up_the_gate_hands_out_its_grain_factory()
    {
        var gate = new BackendClusterGate(new SafeModeState(false, null));

        gate.Up(grains);

        gate.Status.State.Should().Be(BackendSiloState.Up);
        gate.Grains.Should().BeSameAs(grains);
    }

    [Fact]
    public void A_silo_that_is_restarting_hands_out_nothing_and_the_exception_names_the_reason()
    {
        var gate = new BackendClusterGate(new SafeModeState(false, null));
        gate.Up(grains);

        gate.Restarting("the silo ended on its own");

        gate.Status.Should().Be(new BackendSiloStatus(BackendSiloState.Restarting, "the silo ended on its own"));
        var read = () => gate.Grains;
        read.Should().Throw<WorkflowHostStartingException>().WithMessage("*restarting*the silo ended on its own*");
    }

    [Fact]
    public void In_safe_mode_the_gate_says_so_and_refuses_the_grain_factory()
    {
        var gate = new BackendClusterGate(new SafeModeState(true, "Engaged via --safe-mode CLI flag."));

        gate.Status.Should().Be(new BackendSiloStatus(BackendSiloState.SafeMode, "Engaged via --safe-mode CLI flag."));
        var read = () => gate.Grains;
        read.Should().Throw<WorkflowHostStartingException>().WithMessage("*safe mode*");
    }
}
