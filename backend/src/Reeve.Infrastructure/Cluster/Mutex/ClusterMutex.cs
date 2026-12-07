using Microsoft.Extensions.Logging;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Mutex;

public sealed partial class ClusterMutex : IClusterMutex
{
    private readonly IClusterSlots slots;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly Guid slot;
    private readonly TimeSpan ttl;
    private readonly TimeSpan validFor;
    private readonly TimeSpan renewInterval;
    private readonly CancellationTokenSource lostSource = new();
    private readonly CancellationTokenSource stop;
    private readonly Task<ReplicaPhase> phaseChange;
    private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long renewedAt;
    private int lostFired;
    private int disposeStarted;
    private bool renewalFailing;
    private ITimer? deadline;
    private Task renewal = Task.CompletedTask;
    private Task phaseWatch = Task.CompletedTask;

    internal ClusterMutex(
        IClusterSlots slots, ILogger logger, TimeProvider time, string key, string id, Guid slot,
        long grantedAt, TimeSpan ttl, TimeSpan validFor, TimeSpan renewInterval,
        CancellationTokenSource stop, Task<ReplicaPhase> phaseChange)
    {
        this.slots = slots;
        this.stop = stop;
        this.phaseChange = phaseChange;
        this.time = time;
        this.logger = logger;
        this.slot = slot;
        this.ttl = ttl;
        this.validFor = validFor;
        this.renewInterval = renewInterval;
        Key = key;
        Token = id;
        renewedAt = grantedAt;

        Lost = lostSource.Token;
    }

    public string Key { get; }

    public string Token { get; }

    public CancellationToken Lost { get; }

    public TimeSpan RemainingValidity => Remaining() ?? TimeSpan.Zero;

    public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(IsValid());

    internal ClusterMutex Start()
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return StartLoops();
        }

        using var flow = ExecutionContext.SuppressFlow();
        return StartLoops();
    }

    private ClusterMutex StartLoops()
    {
        var due = validFor - time.GetElapsedTime(Volatile.Read(ref renewedAt));
        deadline = time.CreateTimer(static self => ((ClusterMutex)self!).OnDeadlineTimer(), this, due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
        renewal = RenewLoopAsync();
        phaseWatch = WatchPhaseAsync();
        return this;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) == 1)
        {
            await disposed.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            disposed.TrySetResult();
        }
    }

    private bool IsValid() => Remaining() is not null;

    private TimeSpan? Remaining()
    {
        if (Lost.IsCancellationRequested)
        {
            return null;
        }

        var remaining = validFor - time.GetElapsedTime(Volatile.Read(ref renewedAt));
        if (remaining > TimeSpan.Zero)
        {
            return Lost.IsCancellationRequested ? null : remaining;
        }

        FireLost("its validity deadline passed");
        return null;
    }

    private bool DeadlinePassed() => time.GetElapsedTime(Volatile.Read(ref renewedAt)) >= validFor;

    private async Task DisposeCoreAsync()
    {
        FireLost("the holder disposed it", expected: true);
        deadline?.Dispose();
        await stop.CancelAsync().ConfigureAwait(false);

        await Task.WhenAll(renewal, phaseWatch).ConfigureAwait(false);
        try
        {
            await slots.ReleaseAsync(Key, Token, slot, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Releasing mutex {Key} failed; its slot ends at its time to live.", Key);
        }
    }

    private void FireLost(string reason, bool expected = false)
    {
        if (Interlocked.Exchange(ref lostFired, 1) == 1)
        {
            return;
        }

        var leaving = phaseChange.IsCompletedSuccessfully && phaseChange.Result is ReplicaPhase.Draining or ReplicaPhase.Exited;
        LogMutexLost(logger, expected || leaving ? LogLevel.Debug : LogLevel.Warning, Key, reason);
        try
        {
            lostSource.Cancel();
        }
        catch (Exception e)
        {
            logger.LogError(e, "A callback registered on the loss of mutex {Key} threw.", Key);
        }
    }

    private void OnDeadlineTimer()
    {
        try
        {
            if (Lost.IsCancellationRequested)
            {
                return;
            }

            var remaining = validFor - time.GetElapsedTime(Volatile.Read(ref renewedAt));
            if (remaining <= TimeSpan.Zero)
            {
                FireLost("its validity deadline passed");
                return;
            }

            deadline?.Change(remaining, Timeout.InfiniteTimeSpan);
        }
        catch (Exception e)
        {
            logger.LogError(e, "The deadline check of mutex {Key} failed.", Key);
        }
    }

    private async Task RenewLoopAsync()
    {
        var cancellation = stop.Token;
        try
        {
            using var ticks = new PeriodicTimer(renewInterval, time);
            while (await ticks.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
            {
                if (!await RenewOnceAsync(cancellation).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            logger.LogError(e, "The renewal loop of mutex {Key} failed.", Key);
        }
    }

    private async Task<bool> RenewOnceAsync(CancellationToken cancellation)
    {
        var started = time.GetTimestamp();
        SlotRenewResult answer;
        try
        {
            answer = await slots.RenewAsync(Key, Token, slot, ttl, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellation.IsCancellationRequested)
        {
            LogRenewalFailed(logger, renewalFailing ? LogLevel.Debug : LogLevel.Warning, e, Key);
            renewalFailing = true;
            return true;
        }

        switch (answer)
        {
            case SlotRenewResult.Renewed:
                renewalFailing = false;
                Extend(started);
                return true;
            case SlotRenewResult.Unknown:
                LogRenewalUnknown(logger, Key);
                return true;
            default:
                FireLost($"its renewal answered {answer}");
                return false;
        }
    }

    private void Extend(long started)
    {
        if (Lost.IsCancellationRequested)
        {
            return;
        }

        if (DeadlinePassed())
        {
            FireLost("its validity deadline passed before a renewal answered");
            return;
        }

        Volatile.Write(ref renewedAt, started);
    }

    private async Task WatchPhaseAsync()
    {
        var cancellation = stop.Token;
        try
        {
            var seen = await phaseChange.ConfigureAwait(false);
            FireLost($"the replica is {seen}");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            logger.LogError(e, "The phase watch of mutex {Key} failed; renewals and the deadline still bound it.", Key);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The renewal of mutex {Key} is not known; it is retried at the next interval.")]
    private static partial void LogRenewalUnknown(ILogger logger, string key);

    [LoggerMessage(Message = "Mutex {Key} is lost: {Reason}.")]
    private static partial void LogMutexLost(ILogger logger, LogLevel level, string key, string reason);

    [LoggerMessage(Message = "Renewing mutex {Key} failed; it is retried at the next interval.")]
    private static partial void LogRenewalFailed(ILogger logger, LogLevel level, Exception exception, string key);
}
