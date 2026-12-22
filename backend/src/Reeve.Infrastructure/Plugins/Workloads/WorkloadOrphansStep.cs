using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Plugins.Workloads;

public sealed class WorkloadOrphansStep(WorkloadOrphanSweep sweep) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var result = await sweep.SweepAsync(stop).ConfigureAwait(false);
        if (result.Failed.Count > 0)
        {
            throw new AggregateException(
                $"{result.Failed.Count} orphaned workload(s) could not be torn down.", result.Failed.Select(failed => failed.Cause));
        }

        return new StepOutcome.Done(result.Refused switch
        {
            true when result.Observed.Count > 0 =>
                $"{result.Observed.Count} workloads have no owner. That is more than one pass may remove, so nothing was removed.",
            true => "There is no plugin instance and no application, so nothing was removed.",
            false => null,
        });
    }
}
