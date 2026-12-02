using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public sealed class GatedPoolCaller : IPoolCaller, IDisposable
{
    private const int Waiting = 0;
    private const int Started = 1;
    private const int Abandoned = 2;

    private readonly PoolSession session;
    private readonly TimeProvider timeProvider;
    private readonly int maxOutstanding;
    private readonly object sync = new();
    private readonly LinkedList<Pending> queue = new();
    private readonly Dictionary<string, int> outstandingByOwner = [];
    private int outstanding;
    private bool closed;
    private bool draining;

    public GatedPoolCaller(PoolSession session, TimeProvider timeProvider, int maxOutstanding = PoolCallLimits.MaxOutstanding)
    {
        if (maxOutstanding < 1 || maxOutstanding >= new PoolSessionOptions().MaxConcurrentInbound)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutstanding), "The limit must be at least one and below the default inbound limit of the peer.");
        }

        this.session = session;
        this.timeProvider = timeProvider;
        this.maxOutstanding = maxOutstanding;
    }

    public int Queued
    {
        get
        {
            lock (sync)
            {
                return queue.Count;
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

        IReadOnlyDictionary<string, string>? meta = options.Lane is { } lane
            ? new Dictionary<string, string> { [PoolRequestMeta.Lane] = lane }
            : null;
        var completion = new TaskCompletionSource<TResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending? pending = null;
        pending = new Pending(
            options.Owner,
            options.Deadline,
            timeProvider.GetTimestamp(),
            remaining => Begin(
                pending!,
                completion,
                remaining is { } left && left <= TimeSpan.Zero
                    ? Task.FromException<TResponse>(DeadlineExceeded())
                    : session.CallAsync(target, request, requestInfo, responseInfo, remaining, meta, cancellationToken)));
        pending.Registration = cancellationToken.Register(() => Abandon(pending, () => completion.TrySetCanceled(cancellationToken)));
        pending.Fail = exception => completion.TrySetException(exception);

        var startNow = false;
        lock (sync)
        {
            if (closed)
            {
                pending.Registration.Dispose();
                return Task.FromException<TResponse>(Ended());
            }

            if (queue.Count == 0 && !draining && HasRoom(pending.Owner))
            {
                Take(pending.Owner);
                startNow = true;
            }
            else if (Volatile.Read(ref pending.State) == Waiting)
            {
                pending.Node = queue.AddLast(pending);
                if (options.Deadline is { } deadline)
                {
                    pending.Timer = timeProvider.CreateTimer(
                        _ => Abandon(pending, () => completion.TrySetException(DeadlineExceeded())),
                        null,
                        deadline,
                        Timeout.InfiniteTimeSpan);
                }
            }
        }

        if (startNow)
        {
            if (!pending.TryBegin(timeProvider))
            {
                Release(pending.Owner);
            }
        }
        else
        {
            Drain();
        }

        return completion.Task;
    }

    public void Dispose()
    {
        List<Pending> abandoned;
        lock (sync)
        {
            closed = true;
            abandoned = [.. queue];
            queue.Clear();
            foreach (var pending in abandoned)
            {
                pending.Node = null;
            }
        }

        foreach (var pending in abandoned)
        {
            if (Interlocked.CompareExchange(ref pending.State, Abandoned, Waiting) == Waiting)
            {
                pending.Fail!(Ended());
            }

            pending.Timer?.Dispose();
            pending.Registration.Dispose();
        }
    }

    private static PoolCallException DeadlineExceeded() => new(PoolCallCodes.DeadlineExceeded, "The call exceeded its deadline.");

    private void Abandon(Pending pending, Action complete)
    {
        if (Interlocked.CompareExchange(ref pending.State, Abandoned, Waiting) != Waiting)
        {
            return;
        }

        lock (sync)
        {
            if (pending.Node is { } node)
            {
                queue.Remove(node);
                pending.Node = null;
            }
        }

        pending.Timer?.Dispose();
        pending.Registration.Dispose();
        complete();
    }

    private static PoolCallException Ended() => new(PoolCallCodes.SessionEnded, "The session has ended.");

    private void Begin<TResponse>(Pending pending, TaskCompletionSource<TResponse> completion, Task<TResponse> call) =>
        _ = FinishAsync(pending, completion, call);

    private async Task FinishAsync<TResponse>(Pending pending, TaskCompletionSource<TResponse> completion, Task<TResponse> call)
    {
        try
        {
            completion.TrySetResult(await call.ConfigureAwait(false));
        }
        catch (OperationCanceledException exception)
        {
            completion.TrySetCanceled(exception.CancellationToken);
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
        finally
        {
            pending.Registration.Dispose();
            Release(pending.Owner);
        }
    }

    private bool HasRoom(string? owner) =>
        outstanding < maxOutstanding && (owner is null || !outstandingByOwner.TryGetValue(owner, out var count) || count < PoolCallLimits.MaxOutstandingPerOwner);

    private void Take(string? owner)
    {
        outstanding++;
        if (owner is not null)
        {
            outstandingByOwner[owner] = outstandingByOwner.GetValueOrDefault(owner) + 1;
        }
    }

    private void Free(string? owner)
    {
        outstanding--;
        if (owner is not null && --outstandingByOwner[owner] == 0)
        {
            outstandingByOwner.Remove(owner);
        }
    }

    private void Release(string? owner)
    {
        lock (sync)
        {
            Free(owner);
        }

        Drain();
    }

    private void Drain()
    {
        lock (sync)
        {
            if (draining)
            {
                return;
            }

            draining = true;
        }

        while (true)
        {
            List<Pending> batch = [];
            lock (sync)
            {
                for (var node = queue.First; node is not null && outstanding < maxOutstanding;)
                {
                    var following = node.Next;
                    if (HasRoom(node.Value.Owner))
                    {
                        Take(node.Value.Owner);
                        batch.Add(node.Value);
                        queue.Remove(node);
                        node.Value.Node = null;
                    }

                    node = following;
                }

                if (batch.Count == 0)
                {
                    draining = false;
                    return;
                }
            }

            foreach (var next in batch)
            {
                if (!next.TryBegin(timeProvider))
                {
                    lock (sync)
                    {
                        Free(next.Owner);
                    }
                }
            }
        }
    }

    private sealed class Pending(string? owner, TimeSpan? deadline, long enteredAt, Action<TimeSpan?> begin)
    {
        public int State;
        public string? Owner { get; } = owner;
        public CancellationTokenRegistration Registration;
        public Action<Exception>? Fail;
        public LinkedListNode<Pending>? Node;
        public ITimer? Timer;

        public bool TryBegin(TimeProvider timeProvider)
        {
            if (Interlocked.CompareExchange(ref State, Started, Waiting) != Waiting)
            {
                return false;
            }

            Timer?.Dispose();
            begin(deadline is { } limit ? limit - timeProvider.GetElapsedTime(enteredAt) : null);
            return true;
        }
    }
}
