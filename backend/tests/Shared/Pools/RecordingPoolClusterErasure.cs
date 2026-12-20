using Reeve.Infrastructure.Plugins.Pools.ClusterStore;

namespace Reeve.Tests.Shared;

internal sealed class RecordingPoolClusterErasure(Func<string, CancellationToken, Task>? erase = null) : IPoolClusterErasure
{
    private readonly List<string> erased = [];

    public IReadOnlyList<string> Erased
    {
        get
        {
            lock (erased)
            {
                return [.. erased];
            }
        }
    }

    public Task EraseAsync(string poolId, CancellationToken cancellationToken)
    {
        lock (erased)
        {
            erased.Add(poolId);
        }

        return erase?.Invoke(poolId, cancellationToken) ?? Task.CompletedTask;
    }
}
