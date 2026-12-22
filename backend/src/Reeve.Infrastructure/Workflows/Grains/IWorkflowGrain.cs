using Orleans;
using Orleans.Concurrency;

namespace Reeve.Infrastructure.Workflows.Grains;

[Alias("reeve.workflow.IWorkflowGrain")]
public interface IWorkflowGrain : IGrainWithGuidKey
{
    [Alias("Open")]
    Task<WorkflowStartOpening> Open(WorkflowFire? fire);

    [Alias("Admit")]
    Task<WorkflowStartAnswer> Admit(Guid executionId);

    [OneWay]
    [Alias("PlaceReleased")]
    Task PlaceReleased();

    [Alias("Reconcile")]
    Task Reconcile();

    [Alias("Cancel")]
    Task<WorkflowCancelAnswer> Cancel(Guid executionId);
}
