using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Plugins;

internal sealed class RealtimePushQueue : IAsyncDisposable
{
    private const long FailureLogIntervalMs = 60_000;

    private readonly Queue<Entry> queue = new();
    private readonly object gate = new();
    private readonly SemaphoreSlim signal = new(0);
    private readonly CancellationTokenSource stopping = new();
    private readonly int capacity;
    private readonly long byteBudget;
    private readonly DeviceIngestQueueBudget processBudget;
    private readonly long processByteBudget;
    private readonly Action<string> dropped;
    private readonly ILogger logger;
    private readonly Guid instanceId;
    private readonly Task drain;
    private long queuedBytes;
    private int pending;
    private long failures;
    private long lastFailureLogTicks = long.MinValue;
    private int disposed;
    private TaskCompletionSource? sent;

    internal RealtimePushQueue(
        int capacity,
        long byteBudget,
        DeviceIngestQueueBudget processBudget,
        long processByteBudget,
        Action<string> dropped,
        ILogger logger,
        Guid instanceId)
    {
        this.capacity = capacity;
        this.byteBudget = byteBudget;
        this.processBudget = processBudget;
        this.processByteBudget = processByteBudget;
        this.dropped = dropped;
        this.logger = logger;
        this.instanceId = instanceId;
        drain = UnflowedStart.Run(() => DrainAsync(stopping.Token));
    }

    internal int Pending => Volatile.Read(ref pending);

    internal long QueuedBytes
    {
        get { lock (gate) return queuedBytes; }
    }

    internal long Failures => Interlocked.Read(ref failures);

    internal void Enqueue(Func<CancellationToken, Task> push, long bytes)
    {
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            if (bytes > byteBudget)
            {
                dropped("oversized");
                return;
            }
            if (bytes > processByteBudget - (processBudget.ReservedBytes - queuedBytes))
            {
                dropped("budget");
                return;
            }
            while (queue.Count >= capacity || queuedBytes + bytes > byteBudget || !processBudget.TryReserve(bytes, processByteBudget))
            {
                if (!queue.TryDequeue(out var oldest))
                {
                    dropped("budget");
                    return;
                }
                Release(oldest);
                Settle();
                dropped("evicted");
            }
            queuedBytes += bytes;
            queue.Enqueue(new Entry(push, bytes));
            Interlocked.Increment(ref pending);
        }
        signal.Release();
    }

    private void Release(Entry entry)
    {
        queuedBytes -= entry.Bytes;
        processBudget.Release(entry.Bytes);
    }

    private void Settle()
    {
        if (Interlocked.Decrement(ref pending) == 0) sent?.TrySetResult();
    }

    internal Task SendWaitingAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (pending == 0) return Task.CompletedTask;
            sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return sent.Task.WaitAsync(cancellationToken);
        }
    }

    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            Entry entry;
            lock (gate)
            {
                if (!queue.TryDequeue(out entry)) continue;
                Release(entry);
            }
            try
            {
                await entry.Push(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordFailure(ex);
            }
            finally
            {
                entry = default;
                lock (gate) Settle();
            }
        }
    }

    private void RecordFailure(Exception error)
    {
        var count = Interlocked.Increment(ref failures);
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref lastFailureLogTicks);
        if (previous != long.MinValue && now - previous < FailureLogIntervalMs) return;
        if (Interlocked.CompareExchange(ref lastFailureLogTicks, now, previous) != previous) return;
        logger.LogWarning(error,
            "Plugin instance {InstanceId}: a realtime push failed and was skipped ({Failures} failed so far); device ingest was not held up.",
            instanceId, count);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await drain.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        lock (gate)
        {
            while (queue.TryDequeue(out var entry))
            {
                Release(entry);
                Settle();
            }
        }
        stopping.Dispose();
    }

    private readonly record struct Entry(Func<CancellationToken, Task> Push, long Bytes);
}
