using Orleans;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Alias("reeve.workflow.WorkflowRunDebugCommand")]
public enum WorkflowRunDebugCommand
{
    Step,
    Resume,
}

[GenerateSerializer, Alias("reeve.workflow.WorkflowRunDebugAnswer")]
public enum WorkflowRunDebugAnswer
{
    Released,
    NotPaused,
    Expired,
    NotDebugged,
}
