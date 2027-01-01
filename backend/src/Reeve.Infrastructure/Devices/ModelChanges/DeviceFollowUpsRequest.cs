using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceFollowUpsRequest(IBackendCluster cluster)
{
    public Task AskAsync() =>
        cluster.AskForStepAsync(DeviceFollowUpsStep.Name, "The device follow-ups cannot be asked to run before the backend cluster has started.");
}
