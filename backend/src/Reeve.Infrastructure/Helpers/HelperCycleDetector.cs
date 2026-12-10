namespace Reeve.Infrastructure.Helpers;

public static class HelperCycleDetector
{
    public static IReadOnlyList<IReadOnlyList<string>> FindCycles(
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> graph)
    {
        var walk = new StronglyConnectedWalk(graph);
        foreach (var node in graph.Keys)
        {
            walk.VisitIfNew(node);
        }

        return walk.Cycles;
    }

    private sealed class StronglyConnectedWalk(IReadOnlyDictionary<string, IReadOnlyCollection<string>> graph)
    {
        private readonly Dictionary<string, int> indexes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> lowLinks = new(StringComparer.Ordinal);
        private readonly Stack<string> stack = new();
        private readonly HashSet<string> onStack = new(StringComparer.Ordinal);
        private int index;

        public List<IReadOnlyList<string>> Cycles { get; } = [];

        public void VisitIfNew(string node)
        {
            if (!indexes.ContainsKey(node))
                Visit(node);
        }

        private void Visit(string node)
        {
            indexes[node] = index;
            lowLinks[node] = index++;
            stack.Push(node);
            onStack.Add(node);

            foreach (var neighbour in graph[node])
            {
                if (!indexes.TryGetValue(neighbour, out var neighbourIndex))
                {
                    Visit(neighbour);
                    lowLinks[node] = Math.Min(lowLinks[node], lowLinks[neighbour]);
                }
                else if (onStack.Contains(neighbour))
                {
                    lowLinks[node] = Math.Min(lowLinks[node], neighbourIndex);
                }
            }

            if (lowLinks[node] != indexes[node])
                return;

            var component = new List<string>();
            string member;
            do
            {
                member = stack.Pop();
                onStack.Remove(member);
                component.Add(member);
            } while (!string.Equals(member, node, StringComparison.Ordinal));

            if (component.Count > 1 || graph[node].Contains(node, StringComparer.Ordinal))
                Cycles.Add(component.OrderBy(value => value, StringComparer.Ordinal).ToArray());
        }
    }

    public static bool TryFindCycle(
        string startNode,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> graph,
        out IReadOnlyList<string> cyclePath)
    {
        var stack = new Stack<(string Node, List<string> Path)>();
        stack.Push((startNode, [startNode]));

        var visited = new HashSet<string>(StringComparer.Ordinal) { startNode };

        while (stack.Count > 0)
        {
            var (current, path) = stack.Pop();

            if (!graph.TryGetValue(current, out var neighbours))
                continue;

            foreach (var neighbour in neighbours)
            {
                if (neighbour.Equals(startNode, StringComparison.Ordinal))
                {
                    cyclePath = [.. path, neighbour];
                    return true;
                }

                if (visited.Add(neighbour))
                    stack.Push((neighbour, [.. path, neighbour]));
            }
        }

        cyclePath = [];
        return false;
    }

}
