using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperGraphs(
    IConfigView<HelperState> helpers,
    IConfigView<DeviceState> devices,
    IHelperEvaluationQueue queue,
    ISystemClock clock,
    ILogger<HelperGraphs> logger)
{
    private readonly Lock gate = new();
    private Built? last;

    public HelperGraph? TryGet()
    {
        if (helpers.TryGet() is not { } helperState || devices.TryGet() is not { } deviceState) return null;
        if (Volatile.Read(ref last) is { } built && built.IsOf(helperState, deviceState)) return built.Graph;
        lock (gate)
        {
            var previous = last;
            if (previous is not null && previous.IsOf(helperState, deviceState)) return previous.Graph;
            var graph = HelperGraph.Build(helperState, deviceState);
            Volatile.Write(ref last, new Built(helperState, deviceState, graph));
            Replaced(previous?.Graph, graph);
            return graph;
        }
    }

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

    private sealed record Built(HelperState Helpers, DeviceState Devices, HelperGraph Graph)
    {
        public bool IsOf(HelperState helpers, DeviceState devices) =>
            ReferenceEquals(Helpers, helpers) && ReferenceEquals(Devices, devices);
    }
}
