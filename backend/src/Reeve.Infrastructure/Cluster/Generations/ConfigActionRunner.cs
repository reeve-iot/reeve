using Reeve.Application.Generations;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Generations;

public sealed class ConfigActionRunner(IClusterScopeAccessor scopes, IClusterGenerations generations) : IConfigActionRunner
{
    public async Task<bool> TryRunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var scope = scopes.BeginUnitOfWork();
        if (generations.TryPin() is null) return false;
        await action(cancellationToken);
        return true;
    }
}
