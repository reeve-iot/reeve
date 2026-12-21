using AwesomeAssertions;
using NSubstitute;
using Orleans;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendClusterGateTests
{
    [Fact]
    public void The_gate_refuses_the_grain_factory_until_the_silo_is_up_and_hands_it_out_from_then_on()
    {
        var grains = Substitute.For<IGrainFactory>();
        var gate = new BackendClusterGate();
        var read = () => gate.Grains;
        read.Should().Throw<WorkflowHostStartingException>().WithMessage("*still starting*safe mode*");

        gate.Open(grains);

        gate.Grains.Should().BeSameAs(grains);
    }
}
