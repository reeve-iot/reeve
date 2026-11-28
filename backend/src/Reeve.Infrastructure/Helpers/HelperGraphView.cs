using Reeve.Cluster;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperGraphView(IClusterGenerations generations, HelperGraphs graphs)
{
    public HelperGraph? TryGet() => generations.TryPin() is { } generation ? graphs.Of(generation) : null;
}
