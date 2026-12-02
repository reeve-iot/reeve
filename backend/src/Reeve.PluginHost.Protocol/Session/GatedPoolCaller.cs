using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public sealed class GatedPoolCaller : IPoolCaller, IDisposable
{
    private const int Waiting = 0;
    private const int Started = 1;
    private const int Abandoned = 2;

    private readonly PoolSession session;
    private readonly int maxOutstanding;
    private readonly object sync = new();
    private readonly LinkedList<Pending> queue = new();
    private int outstanding;
    private bool closed;
    private bool draining;

    public GatedPoolCaller(PoolSession session, int maxOutstanding = PoolCallLimits.MaxOutstanding)
    {
        if (maxOutstanding < 1 || maxOutstanding >= new PoolSessionOptions().MaxConcurrentInbound)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutstanding), "The limit must be at least one and below the default inbound limit of the peer.");
        }

        this.session = session;
        this.maxOutstanding = maxOutstanding;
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
        pending = new Pending(() => Begin(
            pending!,
            completion,
            session.CallAsync(target, request, requestInfo, responseInfo, options.Deadline, meta, cancellationToken)));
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

            DropAbandonedHead();
            if (outstanding < maxOutstanding && queue.Count == 0 && !draining)
            {
                outstanding++;
                startNow = true;
            }
            else
            {
                queue.AddLast(pending);
            }
        }

        if (startNow)
        {
            if (!pending.TryBegin())
            {
                Release();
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
        }

        foreach (var pending in abandoned)
        {
            Abandon(pending, () => pending.Fail!(Ended()));
            pending.Registration.Dispose();
        }
    }

    private static void Abandon(Pending pending, Action complete)
    {
        if (Interlocked.CompareExchange(ref pending.State, Abandoned, Waiting) == Waiting)
        {
            complete();
        }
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
            Release();
        }
    }

    private void Release()
    {
        lock (sync)
        {
            outstanding--;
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
            Pending next;
            lock (sync)
            {
                DropAbandonedHead();
                if (outstanding >= maxOutstanding || queue.First is not { } head)
                {
                    draining = false;
                    return;
                }

                next = head.Value;
                queue.RemoveFirst();
                outstanding++;
            }

            if (!next.TryBegin())
            {
                lock (sync)
                {
                    outstanding--;
                }
            }
        }
    }

    private void DropAbandonedHead()
    {
        while (queue.First is { } head && Volatile.Read(ref head.Value.State) == Abandoned)
        {
            queue.RemoveFirst();
        }
    }

    private sealed class Pending(Action begin)
    {
        public int State;
        public CancellationTokenRegistration Registration;
        public Action<Exception>? Fail;

        public bool TryBegin()
        {
            if (Interlocked.CompareExchange(ref State, Started, Waiting) != Waiting)
            {
                return false;
            }

            begin();
            return true;
        }
    }
}
