using Orleans;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Alias("reeve.workflow.WorkflowStartOpening")]
public enum WorkflowStartOpening
{
    Opened,
    DuplicateFire,
}
