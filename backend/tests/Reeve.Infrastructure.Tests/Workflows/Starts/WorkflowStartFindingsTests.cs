#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class WorkflowStartFindingsTests
{
    [Theory]
    [InlineData(MachineLinkRules.CalleeRunPolicy)]
    [InlineData(MachineLinkRules.CalleeUnavailable)]
    public void A_refused_callee_keeps_its_code_and_message_and_points_at_no_node(string code)
    {
        var finding = WorkflowStartFindings.From(
            new MachineLinkException(code, "The callee.", MachineNodePath.Of("call"), Guid.NewGuid()));

        finding.Should().Be(new WorkflowValidationFinding(code, "The callee."));
    }

    [Fact]
    public void A_node_that_cannot_be_lowered_is_named_with_the_calls_it_sits_inside()
    {
        var node = MachineNodePath.Of(new MachineNodeSegment("call", null), new MachineNodeSegment("leaf", "callee"));

        var finding = WorkflowStartFindings.From(new MachineLoweringException(
            MachineLoweringRules.ContainerNotLowered, node, "Node 'leaf' is not lowered."));

        finding.Code.Should().Be(MachineLoweringRules.ContainerNotLowered);
        finding.Message.Should().Contain("Node 'leaf' is not lowered.").And.Contain(node.ToString());
        finding.NodeId.Should().BeNull();
    }

    [Theory]
    [InlineData(MachineLinkRules.GateRefused)]
    [InlineData(MachineLinkRules.GateUnanswered)]
    public void An_answer_of_the_gate_is_not_a_finding(string code)
    {
        var from = () => WorkflowStartFindings.From(new MachineLinkException(code, "No."));

        from.Should().ThrowExactly<InvalidOperationException>();
    }

    [Fact]
    public void A_start_refusal_of_the_machine_keeps_its_code_and_message()
    {
        var finding = WorkflowStartFindings.From(
            new MachineStepException(MachineRules.BlockNotRegistered, "Not registered."));

        finding.Should().Be(new WorkflowValidationFinding(MachineRules.BlockNotRegistered, "Not registered."));
    }
}
