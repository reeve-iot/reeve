using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public sealed class GatedPoolCaller : IPoolCaller, IDisposable
{
    private static Dictionary<string, string>? MetaOf(PoolCallOptions options)
    {
        if (options.Lane is null && options.Binding is null)
        {
            return null;
        }

        var meta = new Dictionary<string, string>(2);
        if (options.Lane is { } lane)
        {
            meta[PoolRequestMeta.Lane] = lane;
        }

        if (options.Binding is { } binding)
        {
            meta[PoolRequestMeta.Binding] = binding.ToString("N");
        }

        return meta;
    }

    private const int Waiting = 0;
    private const int Started = 1;
    private const int Abandoned = 2;

    private readonly PoolSession session;
    private readonly TimeProvider timeProvider;
    private readonly int maxOutstanding;
    private readonly object sync = new();
    private readonly LinkedList<Pending> urgentQueue = new();
    private readonly LinkedList<OwnerQueue> ready = new();
    private readonly Dictionary<string, OwnerQueue> owners = [];
    private readonly OwnerQueue ownerless = new(null);
    private int urgentOutstanding;
    private int outstanding;
    private int queued;
    private bool closed;
    private bool draining;

    public GatedPoolCaller(PoolSession session, TimeProvider timeProvider, int maxOutstanding = PoolCallLimits.MaxOutstanding)
    {
        if (maxOutstanding < 1 || maxOutstanding + PoolCallLimits.MaxUrgentOutstanding >= new PoolSessionOptions().MaxConcurrentInbound)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutstanding), "The limit plus the urgent limit must stay below the default inbound limit of the peer.");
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
                return queued;
            }
        }
    }

    public int TrackedOwners
    {
        get
        {
            lock (sync)
            {
                return owners.Count;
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

        var meta = MetaOf(options);
        var completion = new TaskCompletionSource<TResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending? pending = null;
        pending = new Pending(
            options.Owner,
            options.Urgent,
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
        PoolCallException? refusal = null;
        lock (sync)
        {
            if (closed)
            {
                refusal = Ended();
            }
            else if (pending.Urgent)
            {
                if (urgentQueue.Count == 0 && !draining && urgentOutstanding < PoolCallLimits.MaxUrgentOutstanding)
                {
                    urgentOutstanding++;
                    startNow = true;
                }
                else if (Volatile.Read(ref pending.State) == Waiting)
                {
                    pending.Node = urgentQueue.AddLast(pending);
                    queued++;
                    StartTimer(pending, completion, options.Deadline);
                }
            }
            else
            {
                var queue = QueueOf(pending.Owner);
                pending.Queue = queue;
                if (queue.Calls.Count == 0 && !draining && outstanding < maxOutstanding && HasRoom(queue))
                {
                    Take(queue);
                    startNow = true;
                }
                else if (queue.Calls.Count >= PoolCallLimits.MaxQueuedPerOwner)
                {
                    refusal = new PoolCallException(PoolCallCodes.Busy, "The owner has too many calls waiting.");
                }
                else if (Volatile.Read(ref pending.State) == Waiting)
                {
                    pending.Node = queue.Calls.AddLast(pending);
                    queued++;
                    StartTimer(pending, completion, options.Deadline);
                }

                if (!startNow)
                {
                    Settle(queue);
                }
            }
        }

        if (refusal is not null)
        {
            pending.Registration.Dispose();
            return Task.FromException<TResponse>(refusal);
        }

        if (startNow)
        {
            if (!pending.TryBegin(timeProvider))
            {
                Release(pending);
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
            abandoned = [.. urgentQueue];
            urgentQueue.Clear();
            foreach (var queue in owners.Values.Append(ownerless))
            {
                abandoned.AddRange(queue.Calls);
                queue.Calls.Clear();
                queue.ReadyNode = null;
            }

            owners.Clear();
            ready.Clear();
            queued = 0;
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
                node.List!.Remove(node);
                pending.Node = null;
                queued--;
                if (pending.Queue is { } queue)
                {
                    Settle(queue);
                }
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
            Release(pending);
        }
    }

    private void StartTimer<TResponse>(Pending pending, TaskCompletionSource<TResponse> completion, TimeSpan? deadline)
    {
        if (deadline is { } limit)
        {
            pending.Timer = timeProvider.CreateTimer(
                _ => Abandon(pending, () => completion.TrySetException(DeadlineExceeded())),
                null,
                limit,
                Timeout.InfiniteTimeSpan);
        }
    }

    private OwnerQueue QueueOf(string? owner)
    {
        if (owner is null)
        {
            return ownerless;
        }

        if (!owners.TryGetValue(owner, out var queue))
        {
            queue = new OwnerQueue(owner);
            owners[owner] = queue;
        }

        return queue;
    }

    private static bool HasRoom(OwnerQueue queue) =>
        queue.Owner is null || queue.Outstanding < PoolCallLimits.MaxOutstandingPerOwner;

    private void Take(OwnerQueue queue)
    {
        outstanding++;
        queue.Outstanding++;
    }

    private void Settle(OwnerQueue queue)
    {
        var wanted = queue.Calls.Count > 0 && HasRoom(queue);
        if (wanted && queue.ReadyNode is null)
        {
            queue.ReadyNode = ready.AddLast(queue);
        }
        else if (!wanted && queue.ReadyNode is { } node)
        {
            ready.Remove(node);
            queue.ReadyNode = null;
        }

        if (queue.Owner is not null && queue.Calls.Count == 0 && queue.Outstanding == 0)
        {
            owners.Remove(queue.Owner);
        }
    }

    private void Release(Pending pending)
    {
        lock (sync)
        {
            Free(pending);
        }

        Drain();
    }

    private void Free(Pending pending)
    {
        if (pending.Urgent)
        {
            urgentOutstanding--;
            return;
        }

        var queue = pending.Queue!;
        outstanding--;
        queue.Outstanding--;
        Settle(queue);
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
                while (urgentOutstanding < PoolCallLimits.MaxUrgentOutstanding && urgentQueue.First is { } urgentNode)
                {
                    urgentQueue.RemoveFirst();
                    urgentNode.Value.Node = null;
                    queued--;
                    urgentOutstanding++;
                    batch.Add(urgentNode.Value);
                }

                while (outstanding < maxOutstanding && ready.First is { } readyNode)
                {
                    var queue = readyNode.Value;
                    var head = queue.Calls.First!;
                    queue.Calls.RemoveFirst();
                    head.Value.Node = null;
                    queued--;
                    Take(queue);
                    batch.Add(head.Value);
                    ready.RemoveFirst();
                    queue.ReadyNode = null;
                    Settle(queue);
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
                        Free(next);
                    }
                }
            }
        }
    }

    private sealed class OwnerQueue(string? owner)
    {
        public string? Owner { get; } = owner;
        public LinkedList<Pending> Calls { get; } = new();
        public int Outstanding;
        public LinkedListNode<OwnerQueue>? ReadyNode;
    }

    private sealed class Pending(string? owner, bool urgent, TimeSpan? deadline, long enteredAt, Action<TimeSpan?> begin)
    {
        public int State;
        public string? Owner { get; } = owner;
        public bool Urgent { get; } = urgent;
        public OwnerQueue? Queue;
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
