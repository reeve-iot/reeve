namespace Reeve.PluginHost.Supervision;

internal sealed record SpreadMove<TSilo>(Guid InstanceId, TSilo From, TSilo To);

internal static class SpreadPlanner
{
    public static IReadOnlyList<SpreadMove<TSilo>> Plan<TSilo>(
        IReadOnlyCollection<TSilo> silos,
        IEnumerable<(Guid InstanceId, TSilo Silo)> activations,
        IComparer<TSilo> order)
        where TSilo : notnull
    {
        if (silos.Count == 0)
        {
            return [];
        }

        var held = silos.Distinct().Order(order).ToDictionary(silo => silo, _ => new List<Guid>());
        var seen = activations
            .Where(activation => held.ContainsKey(activation.Silo))
            .GroupBy(activation => activation.InstanceId, activation => activation.Silo)
            .Select(group => (InstanceId: group.Key, Silos: group.Distinct().Order(order).ToList()))
            .OrderBy(instance => instance.Silos.Count)
            .ThenBy(instance => instance.InstanceId);
        foreach (var (instanceId, candidates) in seen)
        {
            held[candidates.MinBy(silo => held[silo].Count)!].Add(instanceId);
        }

        var total = held.Values.Sum(instances => instances.Count);
        var fullest = held.Keys.OrderByDescending(silo => held[silo].Count).ThenBy(silo => silo, order).ToList();
        var quota = fullest
            .Select((silo, rank) => (Silo: silo, Count: (total / held.Count) + (rank < total % held.Count ? 1 : 0)))
            .ToDictionary(share => share.Silo, share => share.Count);
        var surplus = held.SelectMany(pair => pair.Value.Order().Skip(quota[pair.Key]).Select(instanceId => (InstanceId: instanceId, From: pair.Key)));
        var room = held.SelectMany(pair => Enumerable.Repeat(pair.Key, Math.Max(0, quota[pair.Key] - pair.Value.Count)));
        return [.. surplus.Zip(room, (moved, to) => new SpreadMove<TSilo>(moved.InstanceId, moved.From, to))];
    }
}
