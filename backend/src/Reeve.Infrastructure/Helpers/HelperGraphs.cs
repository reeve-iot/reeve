using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperGraphs
{
    private readonly IConfigView<HelperState> helpers;
    private readonly IConfigView<DeviceState> devices;
    private readonly IHelperEvaluationRequests requests;
    private readonly ILogger<HelperGraphs> logger;
    private readonly Lock gate = new();
    private Built? last;

    public HelperGraphs(
        IConfigView<HelperState> helpers,
        IConfigView<DeviceState> devices,
        IHelperEvaluationRequests requests,
        ILogger<HelperGraphs> logger)
    {
        this.helpers = helpers;
        this.devices = devices;
        this.requests = requests;
        this.logger = logger;
        devices.Changed += () => _ = TryGet();
        helpers.Changed += () => _ = TryGet();
        _ = TryGet();
    }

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
            if (previous is not null)
                Redefined(previous.Helpers, helperState);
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
        var released = previousCycles.SelectMany(cycle => cycle.HelperIds)
            .Where(id => !graph.IsCycleMember(id) && graph.ContainsHelper(id));
        var resolvedDifferently = previous is null ? [] : graph.DependentsResolvingDifferentlyThanIn(previous);
        foreach (var helperId in released.Union(resolvedDifferently))
            _ = requests.RequestAsync(helperId);
    }

    private void Redefined(HelperState previous, HelperState current)
    {
        if (ReferenceEquals(previous, current)) return;
        foreach (var record in current.Helpers.Values)
        {
            if (previous.Helpers.TryGetValue(record.Id, out var old)
                && (old.ExpressionBody != record.ExpressionBody || old.DebounceMs != record.DebounceMs
                    || old.Type != record.Type || old.ResultType != record.ResultType))
                _ = requests.RequestAsync(record.Id);
        }
    }

    private sealed record Built(HelperState Helpers, DeviceState Devices, HelperGraph Graph)
    {
        public bool IsOf(HelperState helpers, DeviceState devices) =>
            ReferenceEquals(Helpers, helpers) && ReferenceEquals(Devices, devices);
    }
}
