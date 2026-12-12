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
    private readonly ClassLane urgent = new(PoolCallLimits.MaxUrgentOutstanding);
    private readonly ClassLane reserved = new(PoolCallLimits.MaxReservedOutstanding);
    private readonly ClassLane[] lanes;
    private readonly LinkedList<OwnerQueue> ready = new();
    private readonly Dictionary<string, OwnerQueue> owners = [];
    private readonly OwnerQueue ownerless = new(null);
    private readonly Dictionary<string, int> workOutstanding = [];
    private readonly LinkedList<OwnerQueue> parked = new();
    private int outstanding;
    private int queued;
    private bool closed;
    private bool draining;

    public GatedPoolCaller(PoolSession session, TimeProvider timeProvider, int maxOutstanding = PoolCallLimits.MaxOutstanding)
    {
        if (maxOutstanding < 1 || maxOutstanding + PoolCallLimits.MaxUrgentOutstanding + PoolCallLimits.MaxReservedOutstanding >= new PoolSessionOptions().MaxConcurrentInbound)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutstanding), "The limit plus the urgent and reserved limits must stay below the default inbound limit of the peer.");
        }

        this.session = session;
        this.timeProvider = timeProvider;
        this.maxOutstanding = maxOutstanding;
        lanes = [urgent, reserved];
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
            options.Work,
            options.Class switch
            {
                PoolCallClass.Urgent => urgent,
                PoolCallClass.Reserved => reserved,
                _ => null,
            },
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
            else if (pending.Lane is { } lane)
            {
                startNow = AdmitToLane(pending, completion, options.Deadline, lane);
            }
            else
            {
                AdmitToOwnerQueue(pending, completion, options.Deadline, out startNow, out refusal);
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

    private bool AdmitToLane<TResponse>(Pending pending, TaskCompletionSource<TResponse> completion, TimeSpan? deadline, ClassLane lane)
    {
        if (lane.Calls.Count == 0 && !draining && lane.Outstanding < lane.Limit)
        {
            lane.Outstanding++;
            return true;
        }

        if (Volatile.Read(ref pending.State) == Waiting)
        {
            pending.Node = lane.Calls.AddLast(pending);
            queued++;
            StartTimer(pending, completion, deadline);
        }

        return false;
    }

    private void AdmitToOwnerQueue<TResponse>(Pending pending, TaskCompletionSource<TResponse> completion, TimeSpan? deadline, out bool startNow, out PoolCallException? refusal)
    {
        startNow = false;
        refusal = null;
        var queue = QueueOf(pending.Owner);
        pending.Queue = queue;
        if (queue.Calls.Count == 0 && !draining && outstanding < maxOutstanding && HasRoom(queue) && HasWorkRoom(pending.Work))
        {
            Take(queue, pending.Work);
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
            StartTimer(pending, completion, deadline);
        }

        if (!startNow)
        {
            Settle(queue);
        }
    }

    public void Dispose()
    {
        List<Pending> abandoned;
        lock (sync)
        {
            closed = true;
            abandoned = [.. urgent.Calls, .. reserved.Calls];
            urgent.Calls.Clear();
            reserved.Calls.Clear();
            foreach (var queue in owners.Values.Append(ownerless))
            {
                abandoned.AddRange(queue.Calls);
                queue.Calls.Clear();
                queue.ReadyNode = null;
                queue.ParkedNode = null;
            }

            owners.Clear();
            ready.Clear();
            parked.Clear();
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
        TResponse? result = default;
        Exception? failure = null;
        try
        {
            result = await call.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        await pending.Registration.DisposeAsync().ConfigureAwait(false);
        lock (sync)
        {
            Free(pending);
        }

        switch (failure)
        {
            case null:
                completion.TrySetResult(result!);
                break;
            case OperationCanceledException cancelled:
                completion.TrySetCanceled(cancelled.CancellationToken);
                break;
            default:
                completion.TrySetException(failure);
                break;
        }

        Drain();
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

    private bool HasWorkRoom(string? work) =>
        work is null || !workOutstanding.TryGetValue(work, out var count) || count < PoolCallLimits.MaxOutstandingPerWork;

    private bool HeldByWork(OwnerQueue queue) =>
        queue.Calls.First is { } head && !HasWorkRoom(head.Value.Work);

    private void Take(OwnerQueue queue, string? work)
    {
        outstanding++;
        queue.Outstanding++;
        if (work is not null)
        {
            workOutstanding[work] = workOutstanding.GetValueOrDefault(work) + 1;
        }
    }

    private void ReleaseWork(string work)
    {
        var count = workOutstanding[work] - 1;
        if (count == 0)
        {
            workOutstanding.Remove(work);
        }
        else
        {
            workOutstanding[work] = count;
        }

        for (var node = parked.First; node is not null;)
        {
            var next = node.Next;
            Settle(node.Value);
            node = next;
        }
    }

    private void Settle(OwnerQueue queue)
    {
        var held = queue.Calls.Count > 0 && HasRoom(queue) && HeldByWork(queue);
        if (held && queue.ParkedNode is null)
        {
            queue.ParkedNode = parked.AddLast(queue);
        }
        else if (!held && queue.ParkedNode is { } parkedNode)
        {
            parked.Remove(parkedNode);
            queue.ParkedNode = null;
        }

        var wanted = queue.Calls.Count > 0 && HasRoom(queue) && !held;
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
        if (pending.Lane is { } lane)
        {
            lane.Outstanding--;
            return;
        }

        var queue = pending.Queue!;
        outstanding--;
        queue.Outstanding--;
        Settle(queue);
        if (pending.Work is { } work)
        {
            ReleaseWork(work);
        }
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
            List<OwnerQueue> served = [];
            lock (sync)
            {
                DrainLanes(batch);
                DrainReadyQueues(batch, served);

                foreach (var queue in served)
                {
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

    private void DrainLanes(List<Pending> batch)
    {
        foreach (var lane in lanes)
        {
            while (lane.Outstanding < lane.Limit && lane.Calls.First is { } laneNode)
            {
                lane.Calls.RemoveFirst();
                laneNode.Value.Node = null;
                queued--;
                lane.Outstanding++;
                batch.Add(laneNode.Value);
            }
        }
    }

    private void DrainReadyQueues(List<Pending> batch, List<OwnerQueue> served)
    {
        while (outstanding < maxOutstanding && ready.First is { } readyNode)
        {
            var queue = readyNode.Value;
            if (!HasRoom(queue) || HeldByWork(queue))
            {
                Settle(queue);
                continue;
            }

            var head = queue.Calls.First!;
            queue.Calls.RemoveFirst();
            head.Value.Node = null;
            queued--;
            Take(queue, head.Value.Work);
            batch.Add(head.Value);
            ready.RemoveFirst();
            queue.ReadyNode = null;
            served.Add(queue);
        }
    }

    private sealed class ClassLane(int limit)
    {
        public int Limit { get; } = limit;
        public LinkedList<Pending> Calls { get; } = new();
        public int Outstanding;
    }

    private sealed class OwnerQueue(string? owner)
    {
        public string? Owner { get; } = owner;
        public LinkedList<Pending> Calls { get; } = new();
        public int Outstanding;
        public LinkedListNode<OwnerQueue>? ReadyNode;
        public LinkedListNode<OwnerQueue>? ParkedNode;
    }

    private sealed class Pending(string? owner, string? work, ClassLane? lane, TimeSpan? deadline, long enteredAt, Action<TimeSpan?> begin)
    {
        public int State;
        public string? Owner { get; } = owner;
        public string? Work { get; } = work;
        public ClassLane? Lane { get; } = lane;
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
