using Orleans;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Alias("reeve.workflow.WorkflowCancelAnswer")]
public enum WorkflowCancelAnswer
{
    Cancelled,
    ForwardedToRun,
    AlreadyFinished,
    Missing,
}
