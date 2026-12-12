using System.Collections.Concurrent;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Tests.Cluster.Mutex;

internal sealed record AcquireCall(string Key, string Id, int Limit, TimeSpan Ttl);

internal sealed record RenewCall(string Key, string Id, Guid Token, TimeSpan Ttl);

internal sealed record ReleaseCall(string Key, string Id, Guid? Token);

internal sealed class FakeSlots(TimeProvider time) : IClusterSlots
{
    internal static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly object gate = new();
    private readonly SemaphoreSlim acquireEntered = new(0);
    private readonly List<(string Key, string Id, TaskCompletionSource Signal)> releaseWaits = [];
    private readonly List<(string Key, string Id)> releasesDone = [];
    private readonly Dictionary<(string Key, string Id), (Guid Token, DateTimeOffset Expires)> rows = [];
    private readonly SemaphoreSlim renewed = new(0);
    private int sequence;

    public ConcurrentQueue<AcquireCall> Acquires { get; } = new();

    public ConcurrentQueue<RenewCall> Renews { get; } = new();

    public ConcurrentQueue<ReleaseCall> Releases { get; } = new();

    public ConcurrentQueue<(int Order, string Kind)> Order { get; } = new();

    public SlotAcquireResult? NextAcquire { get; set; }

    public ConcurrentQueue<SlotAcquireResult> AcquireAnswers { get; } = new();

    public Exception? AcquireFailure { get; set; }

    public Action? DuringAcquire { get; set; }

    public ConcurrentQueue<Guid> Granted { get; } = new();

    public Func<RenewCall, CancellationToken, Task<SlotRenewResult>>? RenewScript { get; set; }

    public Func<ReleaseCall, Task<bool>>? ReleaseScript { get; set; }

    public Func<AcquireCall, CancellationToken, Task<SlotAcquireResult>>? AcquireScript { get; set; }

    public Func<ReleaseCall, CancellationToken, Task<bool>>? CancellableReleaseScript { get; set; }

    public async Task NextAcquireEnteredAsync()
    {
        if (!await acquireEntered.WaitAsync(Bound))
        {
            throw new TimeoutException("No acquire call came.");
        }
    }

    public Task ReleasedAsync(string key, string id)
    {
        lock (gate)
        {
            if (releasesDone.Contains((key, id)))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            releaseWaits.Add((key, id, signal));
            return signal.Task;
        }
    }

    public int ValidRows(string key)
    {
        lock (gate)
        {
            return rows.Count(row => row.Key.Key == key && row.Value.Expires > time.GetUtcNow());
        }
    }

    public async Task NextRenewAsync()
    {
        if (!await renewed.WaitAsync(FakeSlots.Bound))
        {
            throw new TimeoutException("No renewal call came.");
        }
    }

    public Task<bool> RenewCameWithinAsync(TimeSpan wait) => renewed.WaitAsync(wait);

    public Task<SlotAcquireResult> AcquireAsync(string key, string id, int limit, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        Record("acquire");
        var call = new AcquireCall(key, id, limit, ttl);
        Acquires.Enqueue(call);
        acquireEntered.Release();
        DuringAcquire?.Invoke();
        if (AcquireFailure is { } failure)
        {
            return Task.FromException<SlotAcquireResult>(failure);
        }

        if (AcquireScript is { } script)
        {
            return RunAcquireScriptAsync(script, call, cancellationToken);
        }

        if (AcquireAnswers.TryDequeue(out var queued))
        {
            NextAcquire = queued;
        }

        if (NextAcquire is { } scripted)
        {
            NextAcquire = null;
            if (scripted is SlotAcquireResult.Acquired scriptedGrant)
            {
                Granted.Enqueue(scriptedGrant.Token);
            }

            return Task.FromResult(scripted);
        }

        lock (gate)
        {
            var now = time.GetUtcNow();
            if (rows.TryGetValue((key, id), out var own) && own.Expires > now)
            {
                rows[(key, id)] = (own.Token, now + ttl);
                Granted.Enqueue(own.Token);
                return Task.FromResult<SlotAcquireResult>(new SlotAcquireResult.Acquired(own.Token));
            }

            foreach (var ended in rows.Where(row => row.Key.Key == key && row.Value.Expires <= now).Select(row => row.Key).ToList())
            {
                rows.Remove(ended);
            }

            if (rows.Count(row => row.Key.Key == key) >= limit)
            {
                return Task.FromResult<SlotAcquireResult>(new SlotAcquireResult.Full());
            }

            var token = Guid.NewGuid();
            rows[(key, id)] = (token, now + ttl);
            Granted.Enqueue(token);
            return Task.FromResult<SlotAcquireResult>(new SlotAcquireResult.Acquired(token));
        }
    }

    private async Task<SlotAcquireResult> RunAcquireScriptAsync(Func<AcquireCall, CancellationToken, Task<SlotAcquireResult>> script, AcquireCall call, CancellationToken cancellationToken)
    {
        var answer = await script(call, cancellationToken);
        if (answer is SlotAcquireResult.Acquired granted)
        {
            Granted.Enqueue(granted.Token);
        }

        return answer;
    }

    public async Task<SlotRenewResult> RenewAsync(string key, string id, Guid token, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        Record("renew");
        var call = new RenewCall(key, id, token, ttl);
        Renews.Enqueue(call);
        renewed.Release();
        if (RenewScript is { } script)
        {
            return await script(call, cancellationToken);
        }

        lock (gate)
        {
            var now = time.GetUtcNow();
            if (rows.TryGetValue((key, id), out var row) && row.Token == token && row.Expires > now)
            {
                rows[(key, id)] = (token, now + ttl);
                return SlotRenewResult.Renewed;
            }

            return SlotRenewResult.Ended;
        }
    }

    public async Task<bool> ReleaseAsync(string key, string id, Guid? token, CancellationToken cancellationToken = default)
    {
        Record("release");
        var call = new ReleaseCall(key, id, token);
        Releases.Enqueue(call);
        try
        {
            if (CancellableReleaseScript is { } cancellable)
            {
                return await cancellable(call, cancellationToken);
            }

            if (ReleaseScript is { } script)
            {
                return await script(call);
            }

            lock (gate)
            {
                return rows.TryGetValue((key, id), out var row) && (token is null || row.Token == token) && rows.Remove((key, id));
            }
        }
        finally
        {
            MarkReleased(key, id);
        }
    }

    private void MarkReleased(string key, string id)
    {
        List<TaskCompletionSource> signals;
        lock (gate)
        {
            releasesDone.Add((key, id));
            signals = [.. releaseWaits.Where(wait => wait.Key == key && wait.Id == id).Select(wait => wait.Signal)];
            releaseWaits.RemoveAll(wait => wait.Key == key && wait.Id == id);
        }

        foreach (var signal in signals)
        {
            signal.TrySetResult();
        }
    }

    private void Record(string kind) => Order.Enqueue((Interlocked.Increment(ref sequence), kind));
}
