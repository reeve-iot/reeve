using Orleans;
using Orleans.Concurrency;

namespace Reeve.Infrastructure.Workflows.Grains;

[Alias("reeve.workflow.IWorkflowRunGrain")]
public interface IWorkflowRunGrain : IGrainWithGuidKey
{
    [OneWay]
    [Alias("Run")]
    Task Run();

    [AlwaysInterleave]
    [ResponseTimeout("1.00:00:00")]
    [Alias("Settled")]
    Task<WorkflowRunSettling> Settled(CancellationToken cancellationToken);

    [AlwaysInterleave]
    [ResponseTimeout("00:00:02")]
    [Alias("Ended")]
    Task<WorkflowRunEnding?> Ended();

    [AlwaysInterleave]
    [Alias("Cancel")]
    Task Cancel();

    [AlwaysInterleave]
    [Alias("Deliver")]
    Task Deliver(WorkflowRunDelivery delivery);

    [AlwaysInterleave]
    [Alias("HandBack")]
    Task HandBack(WorkflowRunHandBack handBack);

    [AlwaysInterleave]
    [Alias("Debug")]
    Task<WorkflowRunDebugAnswer> Debug(WorkflowRunDebugCommand command);

    [AlwaysInterleave]
    [Alias("SetBreakpoints")]
    Task SetBreakpoints(string[] nodeIds);
}
