#pragma warning disable RWMACHINE001

using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Starts;

internal static class WorkflowStartFindings
{
    public static WorkflowValidationFinding From(MachineLinkException refusal) => refusal.Code switch
    {
        MachineLinkRules.CalleeRunPolicy or MachineLinkRules.CalleeUnavailable =>
            new WorkflowValidationFinding(refusal.Code, refusal.Message),
        _ => throw new InvalidOperationException($"The link refusal '{refusal.Code}' is not a finding about a node."),
    };

    public static WorkflowValidationFinding From(MachineLoweringException refusal) =>
        new(refusal.Code, refusal.Node is { } node ? $"{refusal.Message} ({node})" : refusal.Message);

    public static WorkflowValidationFinding From(MachineStepException refusal) =>
        new(refusal.Code, refusal.Message);
}
