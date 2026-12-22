#pragma warning disable RWMACHINE001

using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Grains;

internal static class WorkflowRefusals
{
    public static string OutcomeOf(MachineRunRefusal refusal) => refusal switch
    {
        MachineRunRefusal.Skipped => WorkflowAdmissionOutcomes.Skipped,
        MachineRunRefusal.Dropped => WorkflowAdmissionOutcomes.Dropped,
        MachineRunRefusal.Errored => WorkflowAdmissionOutcomes.Errored,
        _ => throw new InvalidOperationException($"Unknown run refusal {refusal}."),
    };
}
