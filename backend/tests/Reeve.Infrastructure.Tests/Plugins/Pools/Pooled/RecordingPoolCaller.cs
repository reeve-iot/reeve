using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RecordingPoolCaller(IPoolCaller inner) : IPoolCaller
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private readonly List<string> targets = [];
    private readonly List<(string Target, string? Owner)> owners = [];
    private readonly List<(string Target, PoolCallClass Class)> classes = [];
    private readonly List<(string Target, PoolCallOptions Options)> optionsSeen = [];
    private readonly List<(string Target, object Request)> requests = [];
    private readonly List<(string Target, int Count, TaskCompletionSource Signal)> waiting = [];
    private readonly Dictionary<string, Hold> holds = [];
    private readonly Dictionary<string, Block> blocks = [];
    private readonly Dictionary<string, Action> answered = [];
    private readonly Dictionary<string, Exception> failures = [];

    public Func<object, CancellationToken, ValueTask<object>>? Prepare { get; set; }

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

    public IReadOnlyList<string?> OwnersOf(string target)
    {
        lock (gate)
        {
            return owners.Where(entry => entry.Target == target).Select(entry => entry.Owner).ToList();
        }
    }

    public IReadOnlyList<bool> UrgencyOf(string target) =>
        ClassOf(target).Select(callClass => callClass == PoolCallClass.Urgent).ToList();

    public IReadOnlyList<PoolCallOptions> OptionsOf(string target)
    {
        lock (gate)
        {
            return optionsSeen.Where(entry => entry.Target == target).Select(entry => entry.Options).ToList();
        }
    }

    public IReadOnlyList<PoolCallClass> ClassOf(string target)
    {
        lock (gate)
        {
            return classes.Where(entry => entry.Target == target).Select(entry => entry.Class).ToList();
        }
    }

    public IReadOnlyList<T> RequestsTo<T>(string target)
    {
        lock (gate)
        {
            return requests.Where(entry => entry.Target == target).Select(entry => (T)entry.Request).ToList();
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

    public void FailCalls(string target, Exception failure)
    {
        lock (gate)
        {
            failures[target] = failure;
        }
    }

    public void OnAnswered(string target, Action action)
    {
        lock (gate)
        {
            answered[target] = action;
        }
    }

    public Block BlockCalls(string target)
    {
        var block = new Block();
        lock (gate)
        {
            blocks[target] = block;
        }

        return block;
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
        Block? block;
        Exception? failure;
        lock (gate)
        {
            targets.Add(target);
            owners.Add((target, options.Owner));
            classes.Add((target, options.Class));
            optionsSeen.Add((target, options));
            requests.Add((target, request!));
            var reached = targets.Count(candidate => candidate == target);
            foreach (var entry in waiting.Where(entry => entry.Target == target && reached >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }

            holds.TryGetValue(target, out hold);
            blocks.TryGetValue(target, out block);
            failures.TryGetValue(target, out failure);
        }

        block?.Pass();
        if (hold is not null)
        {
            await hold.PassAsync();
        }

        if (failure is not null)
        {
            throw failure;
        }

        var sent = Prepare is { } prepare ? (TRequest)await prepare(request!, cancellationToken) : request;
        var response = await inner.CallAsync(target, sent, requestInfo, responseInfo, options, cancellationToken);
        Action? afterwards;
        lock (gate)
        {
            answered.TryGetValue(target, out afterwards);
        }

        afterwards?.Invoke();
        return response;
    }

    internal sealed class Hold
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => release.TrySetResult();

        public Task PassAsync() => release.Task;
    }

    internal sealed class Block
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim release = new(false);

        public Task Entered => entered.Task;

        public void Release() => release.Set();

        public void Pass()
        {
            entered.TrySetResult();
            release.Wait();
        }
    }
}
