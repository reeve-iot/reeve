using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RecordingPoolCaller(IPoolCaller inner) : IPoolCaller
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private readonly List<string> targets = [];
    private readonly List<(string Target, int Count, TaskCompletionSource Signal)> waiting = [];
    private readonly Dictionary<string, Hold> holds = [];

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

    public int CountOf(string target) => Targets.Count(candidate => candidate == target);

    public Hold HoldCalls(string target)
    {
        var hold = new Hold();
        lock (gate)
        {
            holds[target] = hold;
        }

        return hold;
    }

    public async Task WaitForCallAsync(string target, int count = 1)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (targets.Count(candidate => candidate == target) >= count)
            {
                return;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((target, count, signal));
        }

        await signal.Task.WaitAsync(HangGuard);
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken)
    {
        Hold? hold;
        lock (gate)
        {
            targets.Add(target);
            var reached = targets.Count(candidate => candidate == target);
            foreach (var entry in waiting.Where(entry => entry.Target == target && reached >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }

            holds.TryGetValue(target, out hold);
        }

        if (hold is not null)
        {
            await hold.PassAsync();
        }

        return await inner.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken);
    }

    internal sealed class Hold
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => release.TrySetResult();

        public Task PassAsync() => release.Task;
    }
}
