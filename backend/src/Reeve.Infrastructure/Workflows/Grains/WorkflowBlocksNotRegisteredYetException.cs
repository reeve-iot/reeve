using Orleans;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Alias("reeve.workflow.WorkflowBlocksNotRegisteredYetException")]
internal sealed class WorkflowBlocksNotRegisteredYetException(Guid workflowId, Guid versionId, string problem)
    : Exception($"Version {versionId} of workflow {workflowId} holds a block that is not registered on this replica: {problem} The run is left as it is and tried again.");
