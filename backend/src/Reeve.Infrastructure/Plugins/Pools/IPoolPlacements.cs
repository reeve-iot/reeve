namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolPlacements
{
    IReadOnlyDictionary<Guid, string> RunningPools();

    string? MoveRefusalOf(Guid instanceId);
}

internal sealed class PoolPlacements(IRunningPluginPools running) : IPoolPlacements
{
    public IReadOnlyDictionary<Guid, string> RunningPools() => running.RunningPools();

    public string? MoveRefusalOf(Guid instanceId) => null;
}
