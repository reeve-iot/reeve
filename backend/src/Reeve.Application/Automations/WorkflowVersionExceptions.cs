using Reeve.Contracts;

namespace Reeve.Application.Automations;

public sealed class CannotRollbackToActiveVersionException(int versionNumber)
    : Exception($"Cannot rollback to version {versionNumber} because it is already the active version.")
{
    public int VersionNumber { get; } = versionNumber;
}

public sealed class NoDraftVersionToPublishException(Guid workflowId)
    : Exception($"Workflow '{workflowId}' does not have a draft version to publish.")
{
    public Guid WorkflowId { get; } = workflowId;
}

public sealed class WorkflowSaveNotPublishedException(CreateWorkflowResponse answer, Exception fault)
    : Exception(
        $"The save is stored as the draft of workflow '{answer.Workflow.Id}', and publishing it could not be finished. Publish the draft again later.",
        fault)
{
    public CreateWorkflowResponse Answer { get; } = answer;
}
