using AwesomeAssertions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Automations.Seams;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class ReeveWorkflowExecutionGateTests
{
    [Fact]
    public void Execution_is_suspended_while_the_boot_hold_holds()
    {
        var hold = new SwitchableHold { IsHolding = true };
        var gate = new ReeveWorkflowExecutionGate(new SafeModeState(false, null), hold);

        gate.IsExecutionSuspended.Should().BeTrue();

        hold.IsHolding = false;

        gate.IsExecutionSuspended.Should().BeFalse("the engine reads the gate once per run attempt, so the flip needs no notice");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Safe_mode_suspends_execution_whatever_the_boot_hold_says(bool holding)
    {
        var gate = new ReeveWorkflowExecutionGate(new SafeModeState(true, "test"), new SwitchableHold { IsHolding = holding });

        gate.IsExecutionSuspended.Should().BeTrue();
    }

    [Fact]
    public void Execution_runs_when_neither_holds()
    {
        var gate = new ReeveWorkflowExecutionGate(new SafeModeState(false, null), new SwitchableHold { IsHolding = false });

        gate.IsExecutionSuspended.Should().BeFalse();
    }

    private sealed class SwitchableHold : IWorkflowBootHold
    {
        public bool IsHolding { get; set; }
    }
}
