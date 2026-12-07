using Microsoft.Extensions.Logging;
using Reeve.Application.Common;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed record PoolSessionRequest(
    string PoolId,
    PoolReplicaId ReplicaId,
    int ProcessId,
    Stream FromPool,
    Stream ToPool,
    TimeSpan Heartbeat,
    Func<PoolSessionEnd?, Task> CopiesGone,
    Func<PoolSessionStop, Task> Stop,
    CancellationToken Close = default,
    Action<PoolReplica>? Published = null);

internal sealed record PoolSessionStop(IPoolCaller Caller, Func<Task> CancelSession, Task<PoolSessionEnd> Run);

internal sealed record PoolSessionResult(bool AskedToStop, PoolSessionEnd? End, TimeSpan PublishedFor);

internal sealed partial class PoolSessionHost(
    PoolReplicaDirectory directory,
    IEnumerable<IPoolHostEndpoints> endpoints,
    TimeProvider timeProvider,
    ILoggerFactory loggerFactory)
{
    private readonly ILogger logger = loggerFactory.CreateLogger<PoolSessionHost>();

    internal async Task<PoolSessionResult> RunAsync(PoolSessionRequest request, CancellationToken stopping)
    {
        var sessionOptions = new PoolSessionOptions
        {
            HeartbeatInterval = request.Heartbeat,
            LivenessTimeout = request.Heartbeat * PoolLiveness.Multiple,
        };
        await using var session = new PoolSession(request.FromPool, request.ToPool, sessionOptions, timeProvider, loggerFactory.CreateLogger<PoolSession>());
        using var sessionStop = new CancellationTokenSource();
        using var lost = new CancellationTokenSource();
        using var caller = new GatedPoolCaller(session, timeProvider);
        foreach (var endpoint in endpoints)
        {
            endpoint.Register(session, request.ReplicaId);
        }

        var run = session.RunAsync(sessionStop.Token);
        var replica = new PoolReplica(request.PoolId, request.ReplicaId, request.ProcessId, caller, lost.Token);
        var publishedAt = timeProvider.GetTimestamp();
        var abandonment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PoolPublication? publication = null;
        var asked = false;
        var closed = false;
        PoolSessionEnd? sessionEnd = null;
        TimeSpan publishedFor;
        try
        {
            publication = directory.Publish(
                replica,
                reason =>
                {
                    LogAbandoned(logger, request.PoolId, request.ReplicaId.Value, LogValue.Safe(reason)!);
                    abandonment.TrySetResult();
                },
                session.Ended);
            request.Published?.Invoke(replica);
            LogPublished(logger, request.PoolId, request.ReplicaId.Value, request.ProcessId);
            var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = stopping.Register(() => stopRequested.TrySetResult());
            var closeRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var closeRegistration = request.Close.Register(() => closeRequested.TrySetResult());
            var first = await Task.WhenAny(run, stopRequested.Task, abandonment.Task, closeRequested.Task).ConfigureAwait(false);
            if (first == run)
            {
                sessionEnd = await AwaitEndAsync(run, request.PoolId).ConfigureAwait(false);
            }
            else if (first == stopRequested.Task)
            {
                asked = true;
            }
            else
            {
                closed = first == closeRequested.Task;
                await sessionStop.CancelAsync().ConfigureAwait(false);
                sessionEnd = await AwaitEndAsync(run, request.PoolId).ConfigureAwait(false);
            }
        }
        finally
        {
            publishedFor = timeProvider.GetElapsedTime(publishedAt);
            publication?.Dispose();
            if (asked)
            {
                await CancelLostAsync(lost, request.PoolId).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    await request.CopiesGone(sessionEnd).ConfigureAwait(false);
                }
                finally
                {
                    await CancelLostAsync(lost, request.PoolId).ConfigureAwait(false);
                }
            }
        }

        if (asked)
        {
            await request.Stop(new PoolSessionStop(caller, () => sessionStop.CancelAsync(), run)).ConfigureAwait(false);
            return new PoolSessionResult(true, null, publishedFor);
        }

        if (!closed)
        {
            LogSessionEnded(logger, request.PoolId, sessionEnd!.Value);
        }

        return new PoolSessionResult(false, sessionEnd, publishedFor);
    }

    private async Task<PoolSessionEnd> AwaitEndAsync(Task<PoolSessionEnd> run, string poolId)
    {
        try
        {
            return await run.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogSessionFailed(logger, exception, poolId);
            return PoolSessionEnd.Closed;
        }
    }

    private async Task CancelLostAsync(CancellationTokenSource lost, string poolId)
    {
        try
        {
            await lost.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogSessionFailed(logger, exception, poolId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId} replica {ReplicaId} is running as process {ProcessId}.")]
    private static partial void LogPublished(ILogger logger, string poolId, Guid replicaId, int processId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} ended its session with {End}.")]
    private static partial void LogSessionEnded(ILogger logger, string poolId, PoolSessionEnd end);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId} could not be run.")]
    private static partial void LogSessionFailed(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId} replica {ReplicaId} is abandoned: {Reason}")]
    private static partial void LogAbandoned(ILogger logger, string poolId, Guid replicaId, string reason);
}
