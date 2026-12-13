using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.External;

public interface IExternalPoolSessions
{
    bool IsInGrace(string poolId);

    TimeSpan Grace { get; }

    long CloseStamp(string poolId);

    Task AcceptAsync(
        string poolId,
        string? tokenHash,
        long closeStamp,
        Stream socket,
        CancellationToken aborted,
        Func<CancellationToken, Task<string?>>? currentTokenHash,
        Func<Task>? handshakeAccepted = null);

    Task<bool> CloseAsync(string poolId, string reason);

    Task CloseRevokedAsync(IReadOnlyDictionary<string, string> tokenHashes, CancellationToken superseded);

    bool TryTakeCloseReason(PoolReplicaId replicaId, [NotNullWhen(true)] out string? reason);
}

internal sealed partial class ExternalPoolSessions(
    PoolSessionHost sessions,
    IPoolReplicas replicas,
    PoolMetrics metrics,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    ILogger<ExternalPoolSessions> logger,
    IOptions<PluginPoolsOptions> pools,
    PoolHostSlots hostSlots) : IExternalPoolSessions, IHostedService, IDisposable
{
    internal static readonly TimeSpan ShutdownBound = TimeSpan.FromSeconds(5);

    private const string StoppingReason = "the backend is stopping";

    private const string HostSlotLostReason = "this backend no longer holds the pool's host slot";

    private enum Phase
    {
        Handshaking,
        Live,
        Grace,
    }

    private enum HostRelease
    {
        None,
        ById,
        ByToken,
    }

    private sealed class Slot(string poolId, string? tokenHash)
    {
        internal string PoolId { get; } = poolId;

        internal string? TokenHash { get; } = tokenHash;

        internal CancellationTokenSource Close { get; } = new();

        internal CancellationTokenSource GraceEnd { get; } = new();

        internal Phase Phase { get; set; } = Phase.Handshaking;

        internal string? CloseReason { get; set; }

        internal PoolReplica? Replica { get; set; }

        internal TaskCompletionSource? ShutDown { get; set; }

        internal Guid ReplicaId { get; set; }

        internal bool Admitted { get; set; }

        internal bool Freed { get; set; }

        internal HostRelease HostRelease { get; set; }

        internal Guid HostToken { get; set; }

        internal CancellationTokenSource? RenewStop { get; set; }

        internal Task? Renewal { get; set; }

        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Slot> slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> closeStamps = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> closeReasons = [];
    private readonly List<Task> background = [];
    private readonly List<Task> stoppingWork = [];
    private CancellationTokenRegistration stoppingRegistration;
    private bool stopping;

    private readonly int heartbeatSeconds = pools.Value.HeartbeatSeconds;

    public TimeSpan Grace { get; } = pools.Value.SessionGrace();

    public bool IsInGrace(string poolId)
    {
        lock (gate)
        {
            return slots.TryGetValue(poolId, out var slot) && slot.Phase == Phase.Grace;
        }
    }

    public long CloseStamp(string poolId)
    {
        lock (gate)
        {
            return closeStamps.GetValueOrDefault(poolId);
        }
    }

    public async Task AcceptAsync(
        string poolId,
        string? tokenHash,
        long closeStamp,
        Stream socket,
        CancellationToken aborted,
        Func<CancellationToken, Task<string?>>? currentTokenHash,
        Func<Task>? handshakeAccepted = null)
    {
        if (tokenHash is not null)
        {
            ArgumentNullException.ThrowIfNull(currentTokenHash);
        }

        var slot = new Slot(poolId, tokenHash);

        PoolHandshakeResult result;
        try
        {
            using var handshakeStop = CancellationTokenSource.CreateLinkedTokenSource(aborted, slot.Close.Token, lifetime.ApplicationStopping);
            result = await PoolHandshake.AcceptAsync(
                socket,
                socket,
                PoolBuild.Current,
                heartbeatSeconds,
                (hello, admitToken) => AdmitAsync(slot, hello, closeStamp, admitToken),
                PoolHandshake.Timeout,
                timeProvider,
                handshakeStop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested
            && (slot.Close.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested))
        {
            await ReleaseClosedDuringHandshakeAsync(slot, socket, aborted).ConfigureAwait(false);
            return;
        }
        catch
        {
            await FreeAsync(slot).ConfigureAwait(false);
            throw;
        }

        if (!result.Accepted)
        {
            await FreeAsync(slot).ConfigureAwait(false);
            LogHandshakeRefusal(poolId, result);
            return;
        }

        await RunHandshakeAcceptedAsync(slot, handshakeAccepted).ConfigureAwait(false);

        var token = await ReadRevocationAsync(slot, currentTokenHash, aborted).ConfigureAwait(false);
        if (!token.Proceed)
        {
            return;
        }

        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedBeforeLive = GoLive(slot, token.Revoked);

        if (closedBeforeLive is not null)
        {
            LogClosed(logger, slot.PoolId, slot.ReplicaId, closedBeforeLive);
            await FreeAsync(slot).ConfigureAwait(false);
            return;
        }

        var run = StartSession(slot, result.Hello!, socket, ended);
        await Task.WhenAny(ended.Task, run).ConfigureAwait(false);
    }

    private async Task RunHandshakeAcceptedAsync(Slot slot, Func<Task>? handshakeAccepted)
    {
        try
        {
            if (handshakeAccepted is not null)
            {
                await handshakeAccepted().ConfigureAwait(false);
            }
        }
        catch
        {
            await FreeAsync(slot).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(bool Proceed, string? Revoked)> ReadRevocationAsync(
        Slot slot, Func<CancellationToken, Task<string?>>? currentTokenHash, CancellationToken aborted)
    {
        if (currentTokenHash is null || slot.TokenHash is null)
        {
            return (true, null);
        }

        try
        {
            return (true, RevokedReason(slot.TokenHash, await currentTokenHash(aborted).ConfigureAwait(false)));
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            await FreeAsync(slot).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            LogTokenReadFailed(logger, exception, slot.PoolId);
            await FreeAsync(slot).ConfigureAwait(false);
            return (false, null);
        }
    }

    private string? GoLive(Slot slot, string? revoked)
    {
        lock (gate)
        {
            if (revoked is not null)
            {
                slot.CloseReason ??= revoked;
            }

            var closedBeforeLive = slot.CloseReason;
            if (closedBeforeLive is null)
            {
                slot.Phase = Phase.Live;
            }

            return closedBeforeLive;
        }
    }

    private async Task ReleaseClosedDuringHandshakeAsync(Slot slot, Stream socket, CancellationToken aborted)
    {
        string? closedDuringHandshake;
        bool admitted;
        bool backendStopping;
        lock (gate)
        {
            closedDuringHandshake = slot.CloseReason;
            admitted = slot.Admitted;
            backendStopping = stopping;
        }

        if (closedDuringHandshake is not null && admitted)
        {
            LogClosed(logger, slot.PoolId, slot.ReplicaId, closedDuringHandshake);
        }

        await FreeAsync(slot).ConfigureAwait(false);
        if (!admitted)
        {
            var refusal = backendStopping || lifetime.ApplicationStopping.IsCancellationRequested
                ? PoolRefusals.BackendStopping
                : PoolRefusals.PoolUnexpected;
            await PoolHandshake.RefuseAsync(
                socket, PoolBuild.Current, heartbeatSeconds, refusal, aborted).ConfigureAwait(false);
        }
    }

    private void LogHandshakeRefusal(string poolId, PoolHandshakeResult result)
    {
        if (result.Refusal is { } refusal)
        {
            if (refusal == PoolRefusals.BuildMismatch && result.Hello is { } refused)
            {
                LogBuildMismatch(logger, poolId, refusal, PoolBuild.Printable(refused.Build), PoolBuild.Current);
            }
            else
            {
                LogRefused(logger, poolId, refusal);
            }
        }
    }

    public async Task<bool> CloseAsync(string poolId, string reason)
    {
        Slot slot;
        lock (gate)
        {
            closeStamps[poolId] = closeStamps.GetValueOrDefault(poolId) + 1;
            if (!slots.TryGetValue(poolId, out var found) || found.Phase == Phase.Grace)
            {
                return false;
            }

            slot = found;
            MarkClosed(slot, reason);
        }

        await ShutDownAsync(slot).ConfigureAwait(false);
        return true;
    }

    public async Task CloseRevokedAsync(IReadOnlyDictionary<string, string> tokenHashes, CancellationToken superseded)
    {
        if (superseded.IsCancellationRequested)
        {
            return;
        }

        List<Slot> revoked = [];
        lock (gate)
        {
            if (superseded.IsCancellationRequested)
            {
                return;
            }

            foreach (var slot in slots.Values)
            {
                if (slot.Phase == Phase.Grace || slot.TokenHash is null)
                {
                    continue;
                }

                var reason = RevokedReason(slot.TokenHash, tokenHashes.GetValueOrDefault(slot.PoolId));
                if (reason is null)
                {
                    continue;
                }

                closeStamps[slot.PoolId] = closeStamps.GetValueOrDefault(slot.PoolId) + 1;
                MarkClosed(slot, reason);
                revoked.Add(slot);
            }
        }

        await Task.WhenAll(revoked.Select(ShutDownAsync)).ConfigureAwait(false);
    }

    public bool TryTakeCloseReason(PoolReplicaId replicaId, [NotNullWhen(true)] out string? reason)
    {
        lock (gate)
        {
            return closeReasons.Remove(replicaId.Value, out reason);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        stoppingRegistration = lifetime.ApplicationStopping.Register(OnStopping);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Slot[] all;
        Task[] running;
        lock (gate)
        {
            stopping = true;
            all = [.. slots.Values];
            foreach (var slot in all.Where(slot => slot.Phase != Phase.Grace))
            {
                slot.CloseReason ??= StoppingReason;
            }

            running = [.. background, .. stoppingWork];
        }

        foreach (var slot in all)
        {
            await slot.Close.CancelAsync().ConfigureAwait(false);
            await slot.GraceEnd.CancelAsync().ConfigureAwait(false);
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    public void Dispose() => stoppingRegistration.Dispose();

    private async ValueTask<string?> AdmitAsync(Slot slot, PoolHello hello, long closeStamp, CancellationToken cancellationToken)
    {
        if (Reserve(slot, hello, closeStamp) is { } refused)
        {
            return refused;
        }

        slot.HostRelease = HostRelease.ById;
        var answer = await hostSlots.AcquireAsync(slot.PoolId, hello.PoolReplicaId, cancellationToken).ConfigureAwait(false);
        switch (answer.Outcome)
        {
            case HostSlotOutcome.Full:
                slot.HostRelease = HostRelease.None;
                return PoolRefusals.PoolHostedElsewhere;
            case HostSlotOutcome.NotServing:
                slot.HostRelease = HostRelease.None;
                return PoolRefusals.BackendNotServing;
            case HostSlotOutcome.Unknown:
                await ReleaseHostSlotAsync(slot).ConfigureAwait(false);
                return PoolRefusals.HostSlotUnknown;
        }

        slot.HostToken = answer.Token;
        slot.HostRelease = HostRelease.ByToken;
        string? refusal = null;
        bool cancelled;
        lock (gate)
        {
            cancelled = cancellationToken.IsCancellationRequested;
            if (!cancelled)
            {
                refusal = stopping ? PoolRefusals.BackendStopping
                    : slot.CloseReason is not null ? PoolRefusals.PoolUnexpected
                    : null;
                slot.Admitted = refusal is null;
            }
        }

        if (cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (refusal is not null)
        {
            await ReleaseHostSlotAsync(slot).ConfigureAwait(false);
            return refusal;
        }

        slot.RenewStop = new CancellationTokenSource();
        slot.Renewal = hostSlots.StartRenewal(slot.PoolId, hello.PoolReplicaId, answer.Token, () => HostSlotEndedAsync(slot), slot.RenewStop.Token);
        return null;
    }

    private string? Reserve(Slot slot, PoolHello hello, long closeStamp)
    {
        lock (gate)
        {
            if (stopping)
            {
                return PoolRefusals.BackendStopping;
            }

            if (!string.Equals(hello.PoolId, slot.PoolId, StringComparison.Ordinal) || closeStamps.GetValueOrDefault(slot.PoolId) != closeStamp)
            {
                return PoolRefusals.PoolUnexpected;
            }

            if (replicas.Find(new PoolReplicaId(hello.PoolReplicaId)) is not null
                || slots.Values.Any(held => held.ReplicaId == hello.PoolReplicaId))
            {
                return PoolRefusals.ReplicaUnexpected;
            }

            if (slots.TryGetValue(slot.PoolId, out var taken) && !(taken.Replica?.Lost.IsCancellationRequested ?? false))
            {
                return PoolRefusals.PoolAlreadyConnected;
            }

            slots[slot.PoolId] = slot;
            background.Add(slot.Finished.Task);
            slot.ReplicaId = hello.PoolReplicaId;
            return null;
        }
    }

    private async Task HostSlotEndedAsync(Slot slot)
    {
        lock (gate)
        {
            if (slot.Phase == Phase.Grace)
            {
                return;
            }

            MarkClosed(slot, HostSlotLostReason);
        }

        await ShutDownAsync(slot).ConfigureAwait(false);
    }

    private async Task ReleaseHostSlotAsync(Slot slot)
    {
        HostRelease mode;
        lock (gate)
        {
            mode = slot.HostRelease;
            slot.HostRelease = HostRelease.None;
        }

        if (mode == HostRelease.None)
        {
            return;
        }

        await hostSlots.ReleaseAsync(slot.PoolId, slot.ReplicaId, mode == HostRelease.ByToken ? slot.HostToken : null).ConfigureAwait(false);
    }

    private static string? RevokedReason(string admittedHash, string? currentHash) =>
        currentHash is null ? PluginPoolService.DeletedCloseReason
        : string.Equals(currentHash, admittedHash, StringComparison.Ordinal) ? null
        : PluginPoolService.TokenRotatedCloseReason;

    private void MarkClosed(Slot slot, string reason)
    {
        slot.CloseReason ??= reason;
        if (slot.Phase == Phase.Live)
        {
            closeReasons[slot.ReplicaId] = slot.CloseReason;
        }
    }

    private async Task FreeAsync(Slot slot)
    {
        bool first;
        lock (gate)
        {
            first = !slot.Freed;
            slot.Freed = true;
        }

        if (!first)
        {
            await slot.Finished.Task.ConfigureAwait(false);
            return;
        }

        if (slot.RenewStop is { } renewStop)
        {
            await renewStop.CancelAsync().ConfigureAwait(false);
            await slot.Renewal!.ConfigureAwait(false);
            renewStop.Dispose();
        }

        await ReleaseHostSlotAsync(slot).ConfigureAwait(false);
        lock (gate)
        {
            if (slots.TryGetValue(slot.PoolId, out var current) && ReferenceEquals(current, slot))
            {
                slots.Remove(slot.PoolId);
            }

            background.Remove(slot.Finished.Task);
        }

        slot.Finished.TrySetResult();
    }

    private Task StartSession(Slot slot, PoolHello hello, Stream socket, TaskCompletionSource ended)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return RunSessionAsync(slot, hello, socket, ended);
        }

        using var flow = ExecutionContext.SuppressFlow();
        return RunSessionAsync(slot, hello, socket, ended);
    }

    private async Task RunSessionAsync(Slot slot, PoolHello hello, Stream socket, TaskCompletionSource ended)
    {
        try
        {
            await sessions.RunAsync(
                new PoolSessionRequest(
                    slot.PoolId,
                    new PoolReplicaId(hello.PoolReplicaId),
                    hello.ProcessId,
                    socket,
                    socket,
                    TimeSpan.FromSeconds(heartbeatSeconds),
                    end => SessionEndedAsync(slot, end, ended),
                    stop => stop.CancelSession(),
                    replica =>
                    {
                        lock (gate)
                        {
                            slot.Replica = replica;
                        }

                        LogConnected(logger, slot.PoolId, slot.ReplicaId);
                    },
                    slot.Close.Token),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogSessionFailed(logger, exception, slot.PoolId);
        }
        finally
        {
            await FreeAsync(slot).ConfigureAwait(false);
            ended.TrySetResult();
        }
    }

    private async Task SessionEndedAsync(Slot slot, PoolSessionEnd? end, TaskCompletionSource ended)
    {
        string? reason;
        lock (gate)
        {
            slot.Phase = Phase.Grace;
            reason = slot.CloseReason;
        }

        if (reason is null)
        {
            metrics.Restarted(slot.PoolId);
            LogNotConnected(logger, slot.PoolId, slot.ReplicaId, end?.ToString() ?? "none");
        }
        else
        {
            LogClosed(logger, slot.PoolId, slot.ReplicaId, reason);
        }

        var grace = Task.Delay(Grace, timeProvider, slot.GraceEnd.Token);
        ended.TrySetResult();
        try
        {
            await grace.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OnStopping()
    {
        Slot[] all;
        lock (gate)
        {
            stopping = true;
            all = [.. slots.Values];
            foreach (var slot in all.Where(slot => slot.Phase != Phase.Grace))
            {
                slot.CloseReason ??= StoppingReason;
            }
        }

        foreach (var slot in all)
        {
            var work = ShutDownAsync(slot);
            lock (gate)
            {
                stoppingWork.Add(work);
            }
        }
    }

    private async Task ShutDownAsync(Slot slot)
    {
        TaskCompletionSource shutDown;
        bool first;
        lock (gate)
        {
            first = slot.ShutDown is null;
            slot.ShutDown ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            shutDown = slot.ShutDown;
        }

        if (!first)
        {
            await shutDown.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            await SendShutdownAsync(slot).ConfigureAwait(false);
        }
        finally
        {
            await slot.Close.CancelAsync().ConfigureAwait(false);
            shutDown.TrySetResult();
        }
    }

    private async Task SendShutdownAsync(Slot slot)
    {
        PoolReplica? replica;
        string? reason;
        lock (gate)
        {
            replica = slot.Phase == Phase.Live ? replicas.Find(new PoolReplicaId(slot.ReplicaId)) : null;
            reason = slot.CloseReason;
        }

        if (replica is null)
        {
            return;
        }

        try
        {
            await replica.Caller.CallAsync(
                PoolTargets.Shutdown,
                new PoolShutdown(reason),
                PoolProtocolJson.Default.PoolShutdown,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(ShutdownBound, Class: PoolCallClass.Reserved),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var exceptionType = exception.GetType().Name;
                var code = (exception as PoolCallException)?.Code ?? "none";
                LogShutdownFailed(logger, slot.PoolId, exceptionType, code);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId} replica {ReplicaId} connected.")]
    private static partial void LogConnected(ILogger logger, string poolId, Guid replicaId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} replica {ReplicaId} is not connected: its session ended ({End}).")]
    private static partial void LogNotConnected(ILogger logger, string poolId, Guid replicaId, string end);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId} replica {ReplicaId} is closed: {Reason}.")]
    private static partial void LogClosed(ILogger logger, string poolId, Guid replicaId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} refused a session: {Refusal}.")]
    private static partial void LogRefused(ILogger logger, string poolId, string refusal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} refused a session: {Refusal}. The pool is build {PoolBuild}, this backend is build {BackendBuild}.")]
    private static partial void LogBuildMismatch(ILogger logger, string poolId, string refusal, string poolBuild, string backendBuild);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId} session failed.")]
    private static partial void LogSessionFailed(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId} is closed before it went live: its token could not be read again.")]
    private static partial void LogTokenReadFailed(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Pool {PoolId} did not take the shutdown request ({ExceptionType}, {Code}): its session is ended at once.")]
    private static partial void LogShutdownFailed(ILogger logger, string poolId, string exceptionType, string code);
}
