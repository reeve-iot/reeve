using Reeve.Application.Generations;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Generations;

public sealed class ConfigView<TState>(IClusterScopeAccessor scopes, IClusterGenerations generations, string aggregateType) : IConfigView<TState>
    where TState : class
{
    public TState? TryGet()
    {
        if (scopes.Current is not null) return generations.TryPin()?.Get<TState>(aggregateType);
        using var scope = scopes.BeginUnitOfWork();
        return generations.TryPin()?.Get<TState>(aggregateType);
    }
}
