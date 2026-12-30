using Orleans;
using Orleans.Concurrency;

namespace Reeve.Infrastructure.Workflows.Grains;

[Alias("reeve.workflow.IWorkflowGrain")]
public interface IWorkflowGrain : IGrainWithGuidKey
{
    [Alias("Start")]
    Task<WorkflowStartAnswer> Start(WorkflowRunStart start);

    [AlwaysInterleave]
    [ResponseTimeout("1.00:00:00")]
    [Alias("Placed")]
    Task<WorkflowStartAnswer> Placed(Guid executionId, CancellationToken cancellationToken);

    [OneWay]
    [Alias("PlaceReleased")]
    Task PlaceReleased();

    [OneWay]
    [Alias("Released")]
    Task Released(Guid executionId, long releasedRevision);

    [OneWay]
    [Alias("DebuggerAttached")]
    Task DebuggerAttached(Guid executionId);

    [Alias("Reconcile")]
    Task Reconcile();

    [Alias("Cancel")]
    Task<WorkflowCancelAnswer> Cancel(Guid executionId);
}
