using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Workloads.Engine;

[Alias("reeve.backend.IWorkloadsEngineGrain")]
public interface IWorkloadsEngineGrain : IHomeSingletonGrain;

internal sealed class WorkloadsEngineGrain(
    WorkloadsEngineSeat seat,
    IApplicationClock clock,
    ILogger<WorkloadsEngineGrain> logger) : HomeSingletonGrain(clock, logger), IWorkloadsEngineGrain
{
    protected override void Configure()
    {
    }

    protected override Task OnStartingAsync(CancellationToken cancellationToken)
    {
        seat.Open();
        return Task.CompletedTask;
    }

    protected override Task OnStoppingAsync(DeactivationReason reason, CancellationToken cancellationToken) => seat.CloseAsync();
}
