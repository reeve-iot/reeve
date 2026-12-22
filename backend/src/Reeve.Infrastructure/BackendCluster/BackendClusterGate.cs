using Orleans;
using Reeve.Application.Workflows;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed class BackendClusterGate : IBackendCluster
{
    private volatile IGrainFactory? grains;

    public IGrainFactory Grains =>
        grains ?? throw new WorkflowHostStartingException(
            "This replica has no silo in the backend cluster: it is still starting, or it runs in safe mode.");

    public void Open(IGrainFactory factory) => grains = factory;
}
