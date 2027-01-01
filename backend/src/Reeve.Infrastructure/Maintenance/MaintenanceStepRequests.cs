using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Maintenance;

internal static class MaintenanceStepRequests
{
    public static async Task AskForStepAsync(this IBackendCluster cluster, string step, string notStarted)
    {
        try
        {
            await cluster.Grains.GetGrain<IMaintenanceGrain>(0).StartNowAsync(step).ConfigureAwait(false);
        }
        catch (WorkflowHostStartingException)
        {
            throw new ConfigWorkUnfinishedException(notStarted);
        }
    }
}
