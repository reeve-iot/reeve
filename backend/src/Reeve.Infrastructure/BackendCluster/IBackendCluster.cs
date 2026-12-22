using Orleans;

namespace Reeve.Infrastructure.BackendCluster;

public interface IBackendCluster
{
    IGrainFactory Grains { get; }
}
