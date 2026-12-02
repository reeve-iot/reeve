namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed class PoolOutputTail
{
    internal const int MaxLines = 20;

    private readonly Lock gate = new();
    private readonly Queue<string> lines = new(MaxLines);

    internal void Add(string line)
    {
        lock (gate)
        {
            if (lines.Count == MaxLines)
            {
                lines.Dequeue();
            }

            lines.Enqueue(line);
        }
    }

    internal IReadOnlyList<string> Snapshot()
    {
        lock (gate)
        {
            return [.. lines];
        }
    }
}
