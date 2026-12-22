#pragma warning disable RWMACHINE001

using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Starts;

internal static class WorkflowStartFindings
{
    public static WorkflowValidationFinding From(MachineLinkException refusal) => refusal.Code switch
    {
        MachineLinkRules.CalleeRunPolicy or MachineLinkRules.CalleeUnavailable =>
            At(refusal.Code, refusal.Message, refusal.Node),
        _ => throw new InvalidOperationException($"The link refusal '{refusal.Code}' is not a finding about a node."),
    };

    public static WorkflowValidationFinding From(MachineLoweringException refusal) =>
        At(refusal.Code, refusal.Message, refusal.Node);

    public static WorkflowValidationFinding From(MachineStepException refusal) =>
        At(refusal.Code, refusal.Message, null);

    private static WorkflowValidationFinding At(string code, string message, MachineNodePath? node)
    {
        if (node is null)
        {
            return new WorkflowValidationFinding(code, message);
        }

        var steps = node.Segments.Where((segment, index) => index == 0 || segment.Branch is not null).ToList();
        var canvas = CanvasPath.Root;
        for (var index = 1; index < steps.Count; index++)
        {
            canvas = canvas.Child(steps[index - 1].NodeId, steps[index].Branch!);
        }

        return new WorkflowValidationFinding(code, message) { NodeId = steps[^1].NodeId, CanvasPath = canvas };
    }
}
