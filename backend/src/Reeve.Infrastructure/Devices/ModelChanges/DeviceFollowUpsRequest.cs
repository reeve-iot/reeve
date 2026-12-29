using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceFollowUpsRequest(IBackendCluster cluster)
{
    public async Task AskAsync()
    {
        try
        {
            await cluster.Grains.GetGrain<IMaintenanceGrain>(0).StartNowAsync(DeviceFollowUpsStep.Name).ConfigureAwait(false);
        }
        catch (WorkflowHostStartingException)
        {
            throw new ConfigWorkUnfinishedException("The device follow-ups cannot be asked to run before the backend cluster has started.");
        }
    }
}
