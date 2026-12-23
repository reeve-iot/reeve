using Orleans;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Maintenance;

[Alias("reeve.maintenance.IMaintenanceGrain")]
public interface IMaintenanceGrain : IHomeSingletonGrain
{
    [Alias("RunNow"), ResponseTimeout("00:10:00")]
    Task<StepRun> RunNowAsync(string name);

    [Alias("StartNow")]
    Task StartNowAsync(string name);

    [Alias("GetStatus")]
    Task<IReadOnlyList<StepStatus>> GetStatusAsync();
}
