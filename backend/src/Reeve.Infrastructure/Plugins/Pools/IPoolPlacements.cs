namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolPlacements
{
    IReadOnlyDictionary<Guid, string> RunningPools();
}

internal sealed class PoolPlacements(IRunningPluginPools running) : IPoolPlacements
{
    public IReadOnlyDictionary<Guid, string> RunningPools() => running.RunningPools();
}
