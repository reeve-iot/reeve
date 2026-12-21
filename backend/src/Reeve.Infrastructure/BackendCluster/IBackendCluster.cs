using Orleans;

namespace Reeve.Infrastructure.BackendCluster;

public interface IBackendCluster
{
    BackendSiloStatus Status { get; }

    IGrainFactory Grains { get; }
}
