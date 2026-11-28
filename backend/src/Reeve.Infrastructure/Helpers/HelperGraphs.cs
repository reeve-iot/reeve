using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperGraphs(IHelperEvaluationQueue queue, ISystemClock clock, ILogger<HelperGraphs> logger)
{
    private readonly StateIdentityMemo<HelperState, DeviceState, HelperGraph> memo = new(HelperGraph.Build);
    private HelperGraph? lastBuilt;

    internal HelperGraph Of(IGeneration generation)
    {
        var graph = memo.Get(generation.Get<HelperState>(HelperReconciler.Type), generation.Get<DeviceState>(DeviceReconciler.Type));
        var previous = Volatile.Read(ref lastBuilt);
        if (ReferenceEquals(previous, graph)) return graph;
        var observed = Interlocked.CompareExchange(ref lastBuilt, graph, previous);
        if (ReferenceEquals(observed, previous)) Replaced(previous, graph);
        return graph;
    }

    internal HelperGraph OfForSkip(IGeneration generation) =>
        memo.Get(generation.Get<HelperState>(HelperReconciler.Type), generation.Get<DeviceState>(DeviceReconciler.Type));

    private void Replaced(HelperGraph? previous, HelperGraph graph)
    {
        var previousCycles = previous?.Cycles ?? [];
        foreach (var cycle in graph.Cycles)
        {
            var signature = string.Join("|", cycle.NodeKeys.Order(StringComparer.Ordinal));
            if (previousCycles.Any(old => string.Equals(signature, string.Join("|", old.NodeKeys.Order(StringComparer.Ordinal)), StringComparison.Ordinal))) continue;
            logger.LogWarning("Helper dependency cycle detected: {Cycle}", signature);
        }
        foreach (var released in previousCycles.SelectMany(cycle => cycle.HelperIds).Distinct()
                     .Where(id => !graph.IsCycleMember(id) && graph.ContainsHelper(id)))
            queue.Enqueue(new HelperEvaluationRequest(released, "cycle-released", clock.UtcNow));
    }
}
