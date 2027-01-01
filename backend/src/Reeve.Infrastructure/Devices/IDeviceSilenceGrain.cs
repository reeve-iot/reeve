using Orleans;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Devices;

[Alias("reeve.backend.IDeviceSilenceGrain")]
public interface IDeviceSilenceGrain : IHomeSingletonGrain;
