using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools.External;

internal enum HostSlotOutcome
{
    Granted,
    Full,
    NotServing,
    Unknown,
}

internal readonly record struct HostSlotAnswer(HostSlotOutcome Outcome, Guid Token);

internal sealed partial class PoolHostSlots(
    Lazy<IClusterSlots> slots,
    IOptions<PluginPoolsOptions> pools,
    IOptions<ClusterMutexOptions> mutex,
    IOptions<ClusterOptions> cluster,
    IReplicaIdentity identity,
    TimeProvider timeProvider,
    ILogger<PoolHostSlots> logger)
{
    internal const string KeyPrefix = "plugin-pool-host:";

    internal static string Key(string poolId) => KeyPrefix + poolId;

    internal static string IdOf(string backendReplicaId, Guid processReplicaId) => $"{backendReplicaId}/{processReplicaId:D}";

    internal string Id(Guid processReplicaId) => IdOf(identity.ReplicaId, processReplicaId);

    internal TimeSpan TimeToLive => pools.Value.SessionGrace() + mutex.Value.RenewInterval + cluster.Value.SafetyMargin;

    internal async Task<HostSlotAnswer> AcquireAsync(string poolId, Guid replicaId, CancellationToken handshake)
    {
        using var bound = new CancellationTokenSource(PoolDeadlines.HostSlotAcquire, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(handshake, bound.Token);
        try
        {
            var answer = await slots.Value.AcquireAsync(Key(poolId), Id(replicaId), 1, TimeToLive, linked.Token).ConfigureAwait(false);
            return answer switch
            {
                SlotAcquireResult.Acquired granted => new HostSlotAnswer(HostSlotOutcome.Granted, granted.Token),
                SlotAcquireResult.Full => new HostSlotAnswer(HostSlotOutcome.Full, Guid.Empty),
                SlotAcquireResult.NotServing => new HostSlotAnswer(HostSlotOutcome.NotServing, Guid.Empty),
                _ => LogUnknown(poolId),
            };
        }
        catch (OperationCanceledException) when (handshake.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            LogAcquireTimedOut(logger, poolId, PoolDeadlines.HostSlotAcquire.TotalSeconds);
            return new HostSlotAnswer(HostSlotOutcome.Unknown, Guid.Empty);
        }
        catch (Exception exception)
        {
            LogAcquireFailed(logger, exception, poolId);
            return new HostSlotAnswer(HostSlotOutcome.Unknown, Guid.Empty);
        }
    }

    internal async Task ReleaseAsync(string poolId, Guid replicaId, Guid? token)
    {
        using var bound = new CancellationTokenSource(PoolDeadlines.HostSlotRelease, timeProvider);
        try
        {
            await slots.Value.ReleaseAsync(Key(poolId), Id(replicaId), token, bound.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogReleaseFailed(logger, exception, poolId);
        }
    }

    internal Task StartRenewal(string poolId, Guid replicaId, Guid token, Func<Task> ended, CancellationToken stop)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return RenewAsync(poolId, replicaId, token, ended, stop);
        }

        using var flow = ExecutionContext.SuppressFlow();
        return RenewAsync(poolId, replicaId, token, ended, stop);
    }

    private HostSlotAnswer LogUnknown(string poolId)
    {
        LogAcquireUnknown(logger, poolId);
        return new HostSlotAnswer(HostSlotOutcome.Unknown, Guid.Empty);
    }

    private async Task RenewAsync(string poolId, Guid replicaId, Guid token, Func<Task> ended, CancellationToken stop)
    {
        var failing = false;
        try
        {
            using var ticks = new PeriodicTimer(mutex.Value.RenewInterval, timeProvider);
            while (await ticks.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                SlotRenewResult answer;
                try
                {
                    answer = await slots.Value.RenewAsync(Key(poolId), Id(replicaId), token, TimeToLive, stop).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    if (!failing)
                    {
                        LogRenewalFailed(logger, exception, poolId);
                        failing = true;
                    }

                    continue;
                }

                if (await ApplyRenewAnswerAsync(answer, failing, poolId, ended).ConfigureAwait(false) is not { } stillFailing)
                {
                    return;
                }

                failing = stillFailing;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogRenewalLoopFailed(logger, exception, poolId);
        }
    }

    private async Task<bool?> ApplyRenewAnswerAsync(SlotRenewResult answer, bool failing, string poolId, Func<Task> ended)
    {
        switch (answer)
        {
            case SlotRenewResult.Renewed:
                if (failing)
                {
                    LogRenewalRecovered(logger, poolId);
                    return false;
                }

                return failing;
            case SlotRenewResult.Unknown:
                if (!failing)
                {
                    LogRenewalUnknown(logger, poolId);
                    return true;
                }

                return failing;
            default:
                LogHostSlotEnded(logger, poolId, answer.ToString());
                await ended().ConfigureAwait(false);
                return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId}: the host slot could not be acquired.")]
    private static partial void LogAcquireFailed(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId}: the host slot was not answered within {Seconds} s.")]
    private static partial void LogAcquireTimedOut(ILogger logger, string poolId, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId}: the host slot acquisition ended without an answer.")]
    private static partial void LogAcquireUnknown(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId}: the host slot could not be released; it ends at its time to live.")]
    private static partial void LogReleaseFailed(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId}: the host slot could not be renewed; the session stays and the renewal is tried again.")]
    private static partial void LogRenewalFailed(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId}: the host slot renewal ended without an answer; the session stays and the renewal is tried again.")]
    private static partial void LogRenewalUnknown(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId}: the host slot is renewed again.")]
    private static partial void LogRenewalRecovered(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId}: the host slot renewal answered {Answer}; this backend no longer holds the slot.")]
    private static partial void LogHostSlotEnded(ILogger logger, string poolId, string answer);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId}: the host slot renewal loop failed.")]
    private static partial void LogRenewalLoopFailed(ILogger logger, Exception exception, string poolId);
}
