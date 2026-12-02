using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Storage;

internal sealed class ScriptedStorageCaller : IPoolCaller
{
    private readonly object gate = new();
    private readonly List<string> targets = [];
    private readonly Dictionary<string, Queue<object>> scripts = [];
    private readonly TaskCompletionSource closeSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<string> Targets
    {
        get
        {
            lock (gate)
            {
                return targets.ToList();
            }
        }
    }

    public Task CloseSeen => closeSeen.Task;

    public int CountOf(string target) => Targets.Count(candidate => candidate == target);

    public void Script(string target, params object[] answers)
    {
        lock (gate)
        {
            if (!scripts.TryGetValue(target, out var queue))
            {
                queue = new Queue<object>();
                scripts[target] = queue;
            }

            foreach (var answer in answers)
            {
                queue.Enqueue(answer);
            }
        }
    }

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken)
    {
        object? answer = null;
        lock (gate)
        {
            targets.Add(target);
            if (scripts.TryGetValue(target, out var queue) && queue.Count > 0)
            {
                answer = queue.Dequeue();
            }
        }

        if (target.EndsWith(".close", StringComparison.Ordinal))
        {
            closeSeen.TrySetResult();
        }

        return answer switch
        {
            Exception exception => Task.FromException<TResponse>(exception),
            TResponse response => Task.FromResult(response),
            null => throw new InvalidOperationException($"The test scripted no answer for {target}."),
            _ => throw new InvalidOperationException($"The test scripted a {answer.GetType().Name} for {target}."),
        };
    }
}
