using Orleans;
using Orleans.Concurrency;

namespace Reeve.Infrastructure.Workflows.Debugging;

[Alias("reeve.workflow.IWorkflowDebugSessionGrain")]
internal interface IWorkflowDebugSessionGrain : IGrainWithGuidKey
{
    [Alias("Create")]
    Task Create(Guid workflowId, Guid ownerUserId, string[] breakpointNodeIds);

    [Alias("Get")]
    Task<WorkflowDebugSessionRecord?> Get();

    [Alias("Owner")]
    Task<Guid?> Owner();

    [Alias("Snapshots")]
    Task<WorkflowDebugSnapshotRecord[]> Snapshots();

    [Alias("SetBreakpoints")]
    Task<bool> SetBreakpoints(string[] nodeIds);

    [Alias("Command")]
    Task<WorkflowDebugReply> Command(WorkflowDebugOrder order, Guid? actorUserId);

    [Alias("Delete")]
    Task<WorkflowDebugReply> Delete();

    [Alias("Begin")]
    Task<WorkflowDebugBegin> Begin();

    [Alias("Placed")]
    Task<bool> Placed();

    [Alias("NotStarted")]
    Task NotStarted();

    [AlwaysInterleave]
    [Alias("Attach")]
    Task<WorkflowDebugAttach> Attach();

    [Alias("Paused")]
    Task Paused(WorkflowDebugPauseReport report);

    [Alias("PauseEnded")]
    Task PauseEnded();

    [Alias("NodeFinished")]
    Task NodeFinished(string nodeId, string outputsJson);

    [Alias("Ended")]
    Task Ended(WorkflowDebugEnding ending, DateTimeOffset at);

    [Alias("Detached")]
    Task Detached();
}
