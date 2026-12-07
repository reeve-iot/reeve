using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Common;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed partial class DefaultPoolSupervisor(
    IPoolProcessLauncher launcher,
    IOptions<PluginPoolsOptions> options,
    TimeProvider timeProvider,
    ILoggerFactory loggerFactory,
    IEnumerable<IPoolHostEndpoints> endpoints,
    IHostApplicationLifetime lifetime) : BackgroundService, IPoolReplicas
{
    internal static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);

    private const int LivenessMultiple = 3;

    private sealed class ReplicaEnd
    {
        internal PoolSessionEnd? SessionEnd { get; set; }

        internal bool AskedToStop { get; set; }

        internal bool Killed { get; set; }

        internal bool StoppedBeforeSession { get; set; }
    }

    private readonly DefaultPoolOptions pool = options.Value.Default;
    private readonly ILogger logger = loggerFactory.CreateLogger<DefaultPoolSupervisor>();
    private readonly Lock gate = new();
    private readonly PoolMetrics metrics = new();
    private PoolReplica? current;
    private CancellationToken currentSessionEnded;
    private TaskCompletionSource? abandoned;
    private TaskCompletionSource<PoolReplica> published = NewWaiter();

    internal PoolMetrics Metrics => metrics;

    public override void Dispose()
    {
        metrics.Dispose();
        base.Dispose();
    }

    public PoolReplica? TryGetLocal(string poolId)
    {
        RequireDefault(poolId);
        lock (gate)
        {
            return Live();
        }
    }

    public PoolReplica? Find(PoolReplicaId replicaId)
    {
        lock (gate)
        {
            return Live() is { } replica && replica.ReplicaId == replicaId ? replica : null;
        }
    }

    public void Abandon(PoolReplicaId replicaId, string reason)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (Live() is not { } replica || replica.ReplicaId != replicaId || abandoned is not { } pending)
            {
                return;
            }

            current = null;
            signal = pending;
        }

        LogAbandoned(logger, PoolIds.Default, replicaId.Value, LogValue.Safe(reason)!);
        signal.TrySetResult();
    }

    public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
    {
        RequireDefault(poolId);
        lock (gate)
        {
            return Live() is { } replica
                ? Task.FromResult(replica)
                : published.Task.WaitAsync(cancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            await SuperviseAsync(stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                published.TrySetCanceled();
            }
        }
    }

    private static TaskCompletionSource<PoolReplica> NewWaiter() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void RequireDefault(string poolId)
    {
        if (!string.Equals(poolId, PoolIds.Default, StringComparison.Ordinal))
        {
            throw new ArgumentException($"There is no pool '{poolId}'.", nameof(poolId));
        }
    }

    private async Task SuperviseAsync(CancellationToken stoppingToken)
    {
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        var consecutiveEnds = 0;
        while (!leaving.IsCancellationRequested)
        {
            var publishedFor = await RunReplicaAsync(stoppingToken).ConfigureAwait(false);
            if (leaving.IsCancellationRequested)
            {
                return;
            }

            consecutiveEnds = publishedFor >= pool.StableAfter ? 1 : consecutiveEnds + 1;
            var delay = RestartDelayAfter(consecutiveEnds);
            metrics.Restarted(PoolIds.Default);
            LogRestarting(logger, PoolIds.Default, delay);
            try
            {
                await Task.Delay(delay, timeProvider, leaving.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private TimeSpan RestartDelayAfter(int consecutiveEnds)
    {
        var delay = pool.RestartDelay;
        for (var end = 1; end < consecutiveEnds; end++)
        {
            if (delay >= pool.RestartDelayMax)
            {
                break;
            }

            delay *= 2;
        }

        return delay < pool.RestartDelayMax ? delay : pool.RestartDelayMax;
    }

    private async Task<TimeSpan?> RunReplicaAsync(CancellationToken stoppingToken)
    {
        var replicaId = PoolReplicaId.New();
        var end = new ReplicaEnd();
        IPoolProcess? process = null;
        try
        {
            process = launcher.Launch(
                new PoolLaunchRequest(PoolIds.Default, replicaId, pool.ResolveHostPath()),
                line =>
                {
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        var loggedLine = LogValue.Safe(line)!;
                        LogOutput(logger, PoolIds.Default, loggedLine);
                    }
                });
            return await SuperviseProcessAsync(process, replicaId, end, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            end.AskedToStop = true;
            end.StoppedBeforeSession = true;
            return null;
        }
        catch (Exception exception)
        {
            LogReplicaFailed(logger, exception, PoolIds.Default);
            return null;
        }
        finally
        {
            if (process is not null)
            {
                await ReleaseAsync(process, replicaId, end).ConfigureAwait(false);
            }
        }
    }

    private async Task ReleaseAsync(IPoolProcess process, PoolReplicaId replicaId, ReplicaEnd end)
    {
        try
        {
            if (!end.Killed && !process.Exited.IsCompleted)
            {
                end.Killed = true;
                process.Kill();
            }
        }
        catch (Exception exception)
        {
            LogReplicaFailed(logger, exception, PoolIds.Default);
        }

        try
        {
            await process.DisposeAsync().ConfigureAwait(false);
            if (process.Exited.IsCompletedSuccessfully)
            {
                LogProcessExited(logger, PoolIds.Default, process.Exited.Result);
            }

            ReportEnd(process, replicaId, end);
        }
        catch (Exception exception)
        {
            LogReplicaFailed(logger, exception, PoolIds.Default);
        }
    }

    private void ReportEnd(IPoolProcess process, PoolReplicaId replicaId, ReplicaEnd end)
    {
        int? exitCode = process.Exited.IsCompletedSuccessfully ? process.Exited.Result : null;
        if (!end.StoppedBeforeSession && (!end.AskedToStop || exitCode != 0))
        {
            LogEnded(
                logger,
                PoolIds.Default,
                replicaId.Value,
                end.SessionEnd?.ToString() ?? "none",
                end.AskedToStop,
                end.Killed,
                exitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
                PoolOutputReport.Format(process.LastOutputLines));
        }

        var dropped = process.DroppedOutputLines;
        if (dropped > 0)
        {
            LogOutputDropped(logger, PoolIds.Default, replicaId.Value, dropped);
        }
    }

    private async Task<TimeSpan?> SuperviseProcessAsync(IPoolProcess process, PoolReplicaId replicaId, ReplicaEnd replicaEnd, CancellationToken stoppingToken)
    {
        if (!await AcceptAsync(process, replicaId, stoppingToken).ConfigureAwait(false))
        {
            return null;
        }

        var heartbeat = TimeSpan.FromSeconds(pool.HeartbeatSeconds);
        var sessionOptions = new PoolSessionOptions { HeartbeatInterval = heartbeat, LivenessTimeout = heartbeat * LivenessMultiple };
        await using var session = new PoolSession(process.FromPool, process.ToPool, sessionOptions, timeProvider, loggerFactory.CreateLogger<PoolSession>());
        using var sessionStop = new CancellationTokenSource();
        using var lost = new CancellationTokenSource();
        using var caller = new GatedPoolCaller(session, timeProvider);
        foreach (var endpoint in endpoints)
        {
            endpoint.Register(session, replicaId);
        }

        var run = session.RunAsync(sessionStop.Token);
        var replica = new PoolReplica(PoolIds.Default, replicaId, process.ProcessId, caller, lost.Token);
        var publishedAt = timeProvider.GetTimestamp();
        var abandonment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = false;
        var end = PoolSessionEnd.Closed;
        TimeSpan publishedFor;
        try
        {
            Publish(replica, abandonment, session.Ended);
            LogPublished(logger, PoolIds.Default, replicaId.Value, process.ProcessId);
            var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = stoppingToken.Register(() => stopRequested.TrySetResult());
            var first = await Task.WhenAny(run, stopRequested.Task, abandonment.Task).ConfigureAwait(false);
            if (first == run)
            {
                end = await AwaitEndAsync(run).ConfigureAwait(false);
                replicaEnd.SessionEnd = end;
            }
            else if (first == stopRequested.Task)
            {
                stopping = true;
                replicaEnd.AskedToStop = true;
            }
            else
            {
                await sessionStop.CancelAsync().ConfigureAwait(false);
                end = await AwaitEndAsync(run).ConfigureAwait(false);
                replicaEnd.SessionEnd = end;
            }
        }
        finally
        {
            publishedFor = timeProvider.GetElapsedTime(publishedAt);
            Unpublish(replica, abandonment);
            if (stopping)
            {
                await CancelLostAsync(lost).ConfigureAwait(false);
            }
            else
            {
                await EndProcessAsync(process, replicaEnd, lost).ConfigureAwait(false);
            }
        }

        if (stopping)
        {
            await ShutDownAsync(process, caller, replicaEnd, sessionStop, run).ConfigureAwait(false);
            return null;
        }

        LogSessionEnded(logger, PoolIds.Default, end);
        return publishedFor;
    }

    private async Task<PoolSessionEnd> AwaitEndAsync(Task<PoolSessionEnd> run)
    {
        try
        {
            return await run.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogReplicaFailed(logger, exception, PoolIds.Default);
            return PoolSessionEnd.Closed;
        }
    }

    private async Task EndProcessAsync(IPoolProcess process, ReplicaEnd replicaEnd, CancellationTokenSource lost)
    {
        try
        {
            try
            {
                if (!process.Exited.IsCompleted)
                {
                    replicaEnd.Killed = true;
                    process.Kill();
                }
            }
            catch (Exception exception)
            {
                LogReplicaFailed(logger, exception, PoolIds.Default);
            }

            try
            {
                await process.Exited.WaitAsync(ExitWait, timeProvider, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                LogNotExited(logger, PoolIds.Default, process.ProcessId, ExitWait);
            }
            catch (Exception exception)
            {
                LogReplicaFailed(logger, exception, PoolIds.Default);
            }
        }
        finally
        {
            await CancelLostAsync(lost).ConfigureAwait(false);
        }
    }

    private async Task CancelLostAsync(CancellationTokenSource lost)
    {
        try
        {
            await lost.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogReplicaFailed(logger, exception, PoolIds.Default);
        }
    }

    private async Task<bool> AcceptAsync(IPoolProcess process, PoolReplicaId replicaId, CancellationToken stoppingToken)
    {
        using var handshakeStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var accept = PoolHandshake.AcceptAsync(
            process.FromPool,
            process.ToPool,
            PoolBuild.Current,
            pool.HeartbeatSeconds,
            hello => Admit(hello, replicaId),
            pool.StartTimeout,
            timeProvider,
            handshakeStop.Token);
        var exited = process.Exited;
        if (await Task.WhenAny(accept, exited).ConfigureAwait(false) == exited && !accept.IsCompleted)
        {
            await handshakeStop.CancelAsync().ConfigureAwait(false);
            try
            {
                await accept.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
            }

            LogExitedBeforeHandshake(logger, PoolIds.Default);
            return false;
        }

        var result = await accept.ConfigureAwait(false);
        if (!result.Accepted)
        {
            LogStartRefused(logger, PoolIds.Default, result.Refusal);
        }

        return result.Accepted;
    }

    private static string? Admit(PoolHello hello, PoolReplicaId replicaId) =>
        string.Equals(hello.PoolId, PoolIds.Default, StringComparison.Ordinal) && hello.PoolReplicaId == replicaId.Value
            ? null
            : PoolRefusals.ReplicaUnexpected;

    private async Task ShutDownAsync(IPoolProcess process, GatedPoolCaller caller, ReplicaEnd replicaEnd, CancellationTokenSource sessionStop, Task<PoolSessionEnd> run)
    {
        try
        {
            await caller.CallAsync(
                PoolTargets.Shutdown,
                new PoolEmpty(),
                PoolProtocolJson.Default.PoolEmpty,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(pool.ShutdownTimeout, Class: PoolCallClass.Reserved),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            LogShutdownNotAcknowledged(logger, PoolIds.Default, exception.Code);
        }

        using var exitWindow = new CancellationTokenSource();
        var windowElapsed = Task.Delay(pool.ShutdownTimeout, timeProvider, exitWindow.Token);
        await sessionStop.CancelAsync().ConfigureAwait(false);
        await run.ConfigureAwait(false);
        await process.ToPool.DisposeAsync().ConfigureAwait(false);
        await process.FromPool.DisposeAsync().ConfigureAwait(false);
        var exited = process.Exited;
        if (await Task.WhenAny(exited, windowElapsed).ConfigureAwait(false) != exited)
        {
            LogShutdownKilled(logger, PoolIds.Default);
            replicaEnd.Killed = true;
            process.Kill();
        }

        await exitWindow.CancelAsync().ConfigureAwait(false);
    }

    private PoolReplica? Live() => currentSessionEnded.IsCancellationRequested ? null : current;

    private void Publish(PoolReplica replica, TaskCompletionSource abandonment, CancellationToken sessionEnded)
    {
        TaskCompletionSource<PoolReplica> waiters;
        lock (gate)
        {
            current = replica;
            currentSessionEnded = sessionEnded;
            abandoned = abandonment;
            waiters = published;
            published = NewWaiter();
        }

        waiters.TrySetResult(replica);
    }

    private void Unpublish(PoolReplica replica, TaskCompletionSource abandonment)
    {
        lock (gate)
        {
            if (ReferenceEquals(abandoned, abandonment))
            {
                abandoned = null;
            }

            if (ReferenceEquals(current, replica))
            {
                current = null;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId}: {Line}")]
    private static partial void LogOutput(ILogger logger, string poolId, string line);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId} replica {ReplicaId} is running as process {ProcessId}.")]
    private static partial void LogPublished(ILogger logger, string poolId, Guid replicaId, int processId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} ended its session with {End}.")]
    private static partial void LogSessionEnded(ILogger logger, string poolId, PoolSessionEnd end);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} did not start: the handshake was refused with {Refusal}.")]
    private static partial void LogStartRefused(ILogger logger, string poolId, string? refusal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} did not start: the process exited before the handshake.")]
    private static partial void LogExitedBeforeHandshake(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId} process exited with code {ExitCode}.")]
    private static partial void LogProcessExited(ILogger logger, string poolId, int exitCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId} replica {ReplicaId} ended (session end: {SessionEnd}, asked to stop: {AskedToStop}, killed: {Killed}) with exit code {ExitCode}. Last output: {Output}")]
    private static partial void LogEnded(ILogger logger, string poolId, Guid replicaId, string sessionEnd, bool askedToStop, bool killed, string exitCode, string output);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} replica {ReplicaId} output dropped {Count} lines.")]
    private static partial void LogOutputDropped(ILogger logger, string poolId, Guid replicaId, long count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId} restarts in {Delay}.")]
    private static partial void LogRestarting(ILogger logger, string poolId, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId} could not be run.")]
    private static partial void LogReplicaFailed(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId} replica {ReplicaId} is abandoned: {Reason}")]
    private static partial void LogAbandoned(ILogger logger, string poolId, Guid replicaId, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId} process {ProcessId} did not exit within {Wait} after it was killed.")]
    private static partial void LogNotExited(ILogger logger, string poolId, int processId, TimeSpan wait);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} did not acknowledge the shutdown request: {Code}.")]
    private static partial void LogShutdownNotAcknowledged(ILogger logger, string poolId, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} did not exit after the shutdown request and was killed.")]
    private static partial void LogShutdownKilled(ILogger logger, string poolId);
}
