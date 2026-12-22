#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class WorkflowStartFindingsTests
{
    [Fact]
    public void A_nested_node_is_located_by_the_canvases_around_it()
    {
        var node = MachineNodePath.Of(
            new MachineNodeSegment("loop", null),
            new MachineNodeSegment("choice", "Body"),
            new MachineNodeSegment("leaf", "Then"));

        var finding = WorkflowStartFindings.From(
            new MachineLoweringException(MachineLoweringRules.ContainerNotLowered, node, "Not lowered."));

        finding.Code.Should().Be(MachineLoweringRules.ContainerNotLowered);
        finding.Message.Should().Be("Not lowered.");
        finding.NodeId.Should().Be("leaf");
        finding.CanvasPath.Should().Be(CanvasPath.Root.Child("loop", "Body").Child("choice", "Then"));
    }

    [Fact]
    public void A_generated_part_of_a_node_is_located_at_the_node()
    {
        var node = MachineNodePath.Of(
            new MachineNodeSegment("loop", null), new MachineNodeSegment("$inputs", null));

        var finding = WorkflowStartFindings.From(
            new MachineLoweringException(MachineLoweringRules.ReadOfUnwrittenValue, node, "Unwritten."));

        finding.NodeId.Should().Be("loop");
        finding.CanvasPath!.IsRoot.Should().BeTrue();
    }

    [Theory]
    [InlineData(MachineLinkRules.CalleeRunPolicy)]
    [InlineData(MachineLinkRules.CalleeUnavailable)]
    public void A_refused_callee_is_a_finding_on_the_calling_node(string code)
    {
        var finding = WorkflowStartFindings.From(
            new MachineLinkException(code, "The callee.", MachineNodePath.Of("call"), Guid.NewGuid()));

        finding.Code.Should().Be(code);
        finding.NodeId.Should().Be("call");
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
    public void A_start_refusal_of_the_machine_names_no_node()
    {
        var finding = WorkflowStartFindings.From(
            new MachineStepException(MachineRules.BlockNotRegistered, "Not registered."));

        finding.Code.Should().Be(MachineRules.BlockNotRegistered);
        finding.NodeId.Should().BeNull();
    }
}
