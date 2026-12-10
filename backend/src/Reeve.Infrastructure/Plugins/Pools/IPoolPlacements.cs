using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolPlacements
{
    IReadOnlyDictionary<Guid, string> RunningPools();

    string? MoveRefusalOf(Guid instanceId, string assignedPoolId);
}

internal sealed class PoolPlacements(IRunningPluginPools running, IPluginPoolAssignmentConvergence convergence) : IPoolPlacements
{
    public IReadOnlyDictionary<Guid, string> RunningPools() => running.RunningPools();

    public string? MoveRefusalOf(Guid instanceId, string assignedPoolId) =>
        convergence.RefusalOf(instanceId, assignedPoolId);
}
