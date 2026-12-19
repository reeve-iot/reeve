using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Files;

internal sealed class TypePaths : IPooledTypePaths
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBindings, TypePaths> PerBindings = new();

    public static TypePaths For(Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBindings bindings) => PerBindings.GetValue(bindings, _ => new TypePaths());

    public Dictionary<string, HashSet<string>> Of { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Listed { get; } = [];

    public void Listing(string path)
    {
        lock (Of)
        {
            Listed.Add(path);
        }
    }

    public void Add(string pluginTypeId, string path)
    {
        lock (Of)
        {
            if (!Of.TryGetValue(pluginTypeId, out var paths))
            {
                Of[pluginTypeId] = paths = [];
            }

            paths.Add(path);
        }
    }

    public HashSet<PoolReplicaId> Barred { get; } = [];

    public string? Fallback { get; init; }

    public IReadOnlyList<string> PathsOf(string pluginTypeId, PoolReplicaId asking)
    {
        if (Barred.Contains(asking))
        {
            return [];
        }

        lock (Of)
        {
            var known = Of.TryGetValue(pluginTypeId, out var paths) ? paths.Concat(Listed) : Listed.AsEnumerable();
            return [.. known.Concat(Fallback is { } fallback ? [fallback] : []).Distinct(StringComparer.Ordinal)];
        }
    }
}
