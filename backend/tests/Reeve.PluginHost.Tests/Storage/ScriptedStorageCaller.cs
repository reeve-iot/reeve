using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Storage;

internal sealed class ScriptedStorageCaller : IPoolCaller
{
    private readonly object gate = new();
    private readonly List<string> targets = [];
    private readonly List<(string Target, object? Request)> requests = [];
    private readonly List<(string Target, TimeSpan? Deadline)> deadlines = [];
    private readonly List<PoolRoute?> routes = [];
    private readonly Dictionary<string, Queue<object>> scripts = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource> entered = new();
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

    public IReadOnlyList<TimeSpan?> DeadlinesOf(string target)
    {
        lock (gate)
        {
            return deadlines.Where(entry => entry.Target == target).Select(entry => entry.Deadline).ToList();
        }
    }

    public IReadOnlyList<PoolRoute?> Routes
    {
        get
        {
            lock (gate)
            {
                return routes.ToList();
            }
        }
    }

    public Task CloseSeen => closeSeen.Task;

    public IReadOnlyList<T> RequestsOf<T>(string target)
    {
        lock (gate)
        {
            return requests.Where(entry => entry.Target == target).Select(entry => entry.Request).OfType<T>().ToList();
        }
    }

    public Task WaitForCallAsync(string target) =>
        entered.GetOrAdd(target, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(30));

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
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<TResponse>(cancellationToken);
        }

        object? answer = null;
        lock (gate)
        {
            targets.Add(target);
            requests.Add((target, request));
            deadlines.Add((target, options.Deadline));
            routes.Add(options.Route);
            if (scripts.TryGetValue(target, out var queue) && queue.Count > 0)
            {
                answer = queue.Dequeue();
            }
        }

        entered.GetOrAdd(target, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        if (target.EndsWith(".close", StringComparison.Ordinal))
        {
            closeSeen.TrySetResult();
        }

        return answer switch
        {
            Exception exception => Task.FromException<TResponse>(exception),
            TaskCompletionSource<TResponse> held => held.Task.WaitAsync(cancellationToken),
            TResponse response => Task.FromResult(response),
            null => throw new InvalidOperationException($"The test scripted no answer for {target}."),
            _ => throw new InvalidOperationException($"The test scripted a {answer.GetType().Name} for {target}."),
        };
    }
}
