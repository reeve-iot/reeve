using AwesomeAssertions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Automations.Seams;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class ReeveWorkflowExecutionGateTests
{
    [Fact]
    public void Safe_mode_suspends_execution()
    {
        var gate = new ReeveWorkflowExecutionGate(new SafeModeState(true, "test"));

        gate.IsExecutionSuspended.Should().BeTrue();
    }

    [Fact]
    public void Execution_runs_outside_safe_mode()
    {
        var gate = new ReeveWorkflowExecutionGate(new SafeModeState(false, null));

        gate.IsExecutionSuspended.Should().BeFalse();
    }
}
