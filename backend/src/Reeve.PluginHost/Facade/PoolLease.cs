using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.PluginHost.Facade;

internal sealed partial class PoolLease : IPluginConnectionLease
{
    private const int Owned = 0;
    private const int NoLongerOwned = 1;

    private readonly PoolConnectionOwnership owner;
    private readonly TimeProvider timeProvider;
    private readonly ILogger logger;
    private readonly CancellationTokenSource lost = new();
    private ITimer? timer;
    private long deadline;
    private int state = Owned;
    private int disposed;

    public PoolLease(PoolConnectionOwnership owner, TimeProvider timeProvider, ILogger logger, string id, string resourceId, long sentAt, int validForMs)
    {
        this.owner = owner;
        this.timeProvider = timeProvider;
        this.logger = logger;
        Id = id;
        ResourceId = resourceId;
        deadline = DeadlineOf(timeProvider, sentAt, validForMs);
    }

    public string Id { get; }

    public string ResourceId { get; }

    public CancellationToken Lost => lost.Token;

    public bool IsLost => Volatile.Read(ref state) != Owned;

    public static long DeadlineOf(TimeProvider timeProvider, long sentAt, int validForMs) =>
        checked(sentAt + (validForMs * timeProvider.TimestampFrequency / 1000));

    public static T Unflowed<T>(Func<T> start)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return start();
        }

        using var flow = ExecutionContext.SuppressFlow();
        return start();
    }

    public void Start()
    {
        var created = Unflowed(() => timeProvider.CreateTimer(static self => ((PoolLease)self!).OnTimer(), this, DueIn(), Timeout.InfiniteTimeSpan));
        Interlocked.Exchange(ref timer, created)?.Dispose();
        if (IsLost)
        {
            Interlocked.Exchange(ref timer, null)?.Dispose();
        }
    }

    public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(IsOwned());

    public bool IsOwned()
    {
        if (IsLost)
        {
            return false;
        }

        if (timeProvider.GetTimestamp() < Volatile.Read(ref deadline))
        {
            return true;
        }

        Lose();
        return false;
    }

    public void Extend(long sentAt, int validForMs)
    {
        var candidate = DeadlineOf(timeProvider, sentAt, validForMs);
        long current;
        do
        {
            current = Volatile.Read(ref deadline);
            if (current <= timeProvider.GetTimestamp())
            {
                Lose();
                return;
            }

            if (candidate <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref deadline, candidate, current) != current);

        if (!IsOwned())
        {
            return;
        }

        try
        {
            Volatile.Read(ref timer)?.Change(DueIn(), Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public bool Lose()
    {
        if (Interlocked.CompareExchange(ref state, NoLongerOwned, Owned) != Owned)
        {
            return false;
        }

        Interlocked.Exchange(ref timer, null)?.Dispose();
        owner.Forget(this);
        _ = CancelLostAsync();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        Lose();
        await owner.ReleaseAsync(this).ConfigureAwait(false);
    }

    private TimeSpan DueIn()
    {
        var remaining = timeProvider.GetElapsedTime(timeProvider.GetTimestamp(), Volatile.Read(ref deadline));
        return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
    }

    private void OnTimer()
    {
        if (!IsOwned())
        {
            return;
        }

        try
        {
            Volatile.Read(ref timer)?.Change(DueIn(), Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task CancelLostAsync()
    {
        try
        {
            await lost.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogLostCallbackFailed(logger, exception, ResourceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A callback registered on the loss of the connection lease for {ResourceId} threw.")]
    private static partial void LogLostCallbackFailed(ILogger logger, Exception exception, string resourceId);
}
