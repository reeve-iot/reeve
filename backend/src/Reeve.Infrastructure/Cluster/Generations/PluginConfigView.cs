using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Cluster.Generations;

public sealed class PluginConfigView(IClusterGenerations generations) : IConfigView<PluginConfig>, IGenerationView
{
    private readonly Lock gate = new();
    private IGeneration? readFrom;
    private PluginConfig? latest;
    private PluginConfig? observed;

    public event Action? Changed;

    public PluginConfig? TryGet()
    {
        lock (gate)
        {
            var generation = generations.Current;
            if (ReferenceEquals(generation, readFrom)) return latest;
            readFrom = generation;
            if (generation is null) return latest = null;
            var read = Of(generation);
            return latest = latest is not null && latest.HasContentOf(read) ? latest : read;
        }
    }

    public static PluginConfig Of(IGeneration generation) => new(
        generation.Head,
        generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType),
        generation.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType),
        generation.Get<PluginTypeState>(PluginTypeCatchUp.AggregateType),
        generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType),
        generation.Get<PluginPoolState>(PluginPoolState.AggregateType));

    void IGenerationView.Observe(IGeneration generation)
    {
        var config = TryGet();
        if (config is null || ReferenceEquals(config, observed)) return;
        observed = config;
        Changed?.Invoke();
    }
}
