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
    Action<PoolReplica>? Published = null,
    CancellationToken Close = default);

internal sealed partial class PoolSessionHost(
    PoolReplicaDirectory directory,
    IEnumerable<IPoolHostEndpoints> endpoints,
    TimeProvider timeProvider,
    ILoggerFactory loggerFactory)
{
    private readonly ILogger logger = loggerFactory.CreateLogger<PoolSessionHost>();

    internal async Task RunAsync(PoolSessionRequest request)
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
        var abandonment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PoolPublication? publication = null;
        PoolSessionEnd? sessionEnd = null;
        try
        {
            publication = directory.Publish(
                replica,
                reason =>
                {
                    LogAbandoned(logger, request.PoolId, request.ReplicaId.Value, LogValue.Safe(reason));
                    abandonment.TrySetResult();
                },
                session.Ended);
            request.Published?.Invoke(replica);
            var closeRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var closeRegistration = request.Close.Register(() => closeRequested.TrySetResult());
            var first = await Task.WhenAny(run, abandonment.Task, closeRequested.Task).ConfigureAwait(false);
            if (first != run)
            {
                await sessionStop.CancelAsync().ConfigureAwait(false);
            }

            sessionEnd = await AwaitEndAsync(run, request.PoolId).ConfigureAwait(false);
        }
        finally
        {
            publication?.Dispose();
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId} could not be run.")]
    private static partial void LogSessionFailed(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId} replica {ReplicaId} is abandoned: {Reason}")]
    private static partial void LogAbandoned(ILogger logger, string poolId, Guid replicaId, string reason);
}
