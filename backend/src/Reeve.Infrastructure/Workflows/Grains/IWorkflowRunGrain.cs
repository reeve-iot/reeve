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
    [Alias("Cancel")]
    Task Cancel();
}
