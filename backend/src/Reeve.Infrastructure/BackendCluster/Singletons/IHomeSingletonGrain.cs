using Orleans;

namespace Reeve.Infrastructure.BackendCluster.Singletons;

[Alias("reeve.backend.IHomeSingletonGrain")]
public interface IHomeSingletonGrain : IGrainWithIntegerKey, IRemindable
{
    [Alias("EnsureRunning")]
    Task EnsureRunning();

    [Alias("Report")]
    Task<IReadOnlyList<HomeSingletonWork>> Report();
}
