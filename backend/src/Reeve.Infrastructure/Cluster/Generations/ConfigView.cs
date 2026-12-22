using Reeve.Application.Generations;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Generations;

public sealed class ConfigView<TState>(IClusterScopeAccessor scopes, IClusterGenerations generations, string aggregateType)
    : IConfigView<TState>, IGenerationView
    where TState : class
{
    private object? observed;

    public event Action? Changed;

    public TState? TryGet()
    {
        if (scopes.Current is not null) return generations.TryPin()?.Get<TState>(aggregateType);
        using var scope = scopes.BeginUnitOfWork();
        return generations.TryPin()?.Get<TState>(aggregateType);
    }

    void IGenerationView.Observe(IGeneration generation)
    {
        var state = generation.Get(aggregateType);
        if (state is null || ReferenceEquals(state, observed) || TryGet() is null) return;
        observed = state;
        Changed?.Invoke();
    }
}
