namespace Reeve.Infrastructure.Cluster.Units;

public sealed class HeldUnitKinds
{
    private readonly object sync = new();
    private readonly SortedSet<string> kinds = new(StringComparer.Ordinal);

    internal void Add(string kind)
    {
        lock (sync)
        {
            kinds.Add(kind);
        }
    }

    internal void Remove(string kind)
    {
        lock (sync)
        {
            kinds.Remove(kind);
        }
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (sync)
        {
            return [.. kinds];
        }
    }
}
