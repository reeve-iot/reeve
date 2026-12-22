using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

internal sealed partial class WorkloadSessionRegistry(
    IBackendCluster cluster,
    IBackendReplicas replicas,
    IReplicaRequests requests,
    IWorkloadCommandAwaiter commandAwaiter,
    IOptions<WorkloadGatewayOptions> options,
    TimeProvider time,
    ILogger<WorkloadSessionRegistry> logger) : IWorkloadSessionRegistry, IWorkloadSessionTerminator, IDisposable
{
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AnswerMargin = TimeSpan.FromSeconds(5);

    private readonly Lock gate = new();
    private readonly Dictionary<Guid, LocalSession> local = [];
    private readonly CancellationTokenSource stopping = new();

    public event Action<WorkloadSessionInfo>? LocalSessionOpened;

    public event Action<WorkloadSessionInfo>? LocalSessionClosed;

    public void Dispose() => stopping.Cancel();

    public async ValueTask<AdapterSessionLocation> LocateAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        if (LocalHandle(instanceId) is not null)
        {
            return new AdapterSessionLocation.Here();
        }

        try
        {
            var holder = await GrainOf(instanceId).WhereAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            return holder is null || holder == replicas.Self.ReplicaId
                ? new AdapterSessionLocation.Nowhere()
                : new AdapterSessionLocation.At(holder);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotLocated(logger, exception, instanceId);
            return new AdapterSessionLocation.NotKnownYet();
        }
    }

    public async ValueTask<bool> IsOnlineAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        await GetSessionAsync(instanceId, cancellationToken).ConfigureAwait(false) is not null;

    public async ValueTask<WorkloadSessionInfo?> GetSessionAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        if (LocalHandle(instanceId) is { } handle)
        {
            return handle.Info;
        }

        return await LocateAsync(instanceId, cancellationToken).ConfigureAwait(false) is AdapterSessionLocation.At holder
            ? (await ReadAsync(holder.ReplicaId, instanceId, cancellationToken).ConfigureAwait(false)).SingleOrDefault()
            : null;
    }

    public async ValueTask<IReadOnlyList<WorkloadSessionInfo>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        var others = await Task.WhenAll(replicas.Active
            .Where(replica => replica.ReplicaId != replicas.Self.ReplicaId)
            .Select(replica => ReadAsync(replica.ReplicaId, null, cancellationToken))).ConfigureAwait(false);
        return [.. ReadHere(null).Concat(others.SelectMany(sessions => sessions))
            .GroupBy(session => session.InstanceId)
            .Select(sessions => sessions.MaxBy(session => session.ConnectedAtUtc)!)];
    }

    public async ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);

        var session = new LocalSession(handle);
        LocalSession? replaced;
        lock (gate)
        {
            local.Remove(handle.InstanceId, out replaced);
            local[handle.InstanceId] = session;
        }

        Announce(LocalSessionOpened, handle.Info);
        _ = TellGrainAsync(session);
        if (replaced is not null)
        {
            LogReplaced(logger, replaced.Handle.SessionId, handle.SessionId, handle.InstanceId);
            replaced.Left.TrySetResult();
            await EndAsync(replaced.Handle, "superseded by a newer session", WorkloadSessionDisconnectCause.Superseded, cancellationToken)
                .ConfigureAwait(false);
        }

        return handle.Info;
    }

    public ValueTask<bool> RemoveAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (Take(instanceId, sessionId) is not { } removed)
        {
            return ValueTask.FromResult(false);
        }

        Announce(LocalSessionClosed, removed.Info);
        return ValueTask.FromResult(true);
    }

    public async ValueTask<WorkloadCommandDispatch> SendCommandAsync(
        Guid instanceId, AdapterCommand command, CancellationToken cancellationToken = default) =>
        (await RouteAsync(instanceId, command, null, cancellationToken).ConfigureAwait(false)).Status switch
        {
            WorkloadCommandAwaitStatus.Completed => WorkloadCommandDispatch.Delivered,
            WorkloadCommandAwaitStatus.NoSession => WorkloadCommandDispatch.NoSession,
            _ => WorkloadCommandDispatch.SendFailed,
        };

    public ValueTask<WorkloadCommandAwaitOutcome> SendCommandAndAwaitAsync(
        Guid instanceId, AdapterCommand command, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RouteAsync(instanceId, command, timeout, cancellationToken);

    public async ValueTask<bool> SendFrameAsync(Guid instanceId, SessionEnvelope envelope, CancellationToken cancellationToken = default) =>
        LocalHandle(instanceId) is { } handle && await handle.SendAsync(envelope, cancellationToken).ConfigureAwait(false);

    public async ValueTask<bool> TerminateAsync(Guid instanceId, string reason, CancellationToken cancellationToken = default)
    {
        var close = new CloseAdapterSession(instanceId, null, reason, null);
        return await CloseHereAsync(close, cancellationToken).ConfigureAwait(false)
            || (await LocateAsync(instanceId, cancellationToken).ConfigureAwait(false) is AdapterSessionLocation.At holder
                && await CloseAtAsync(holder.ReplicaId, close, cancellationToken).ConfigureAwait(false));
    }

    internal async Task<bool> CloseHereAsync(CloseAdapterSession close, CancellationToken cancellationToken)
    {
        if (Take(close.WorkloadId, close.SessionId) is not { } handle)
        {
            return false;
        }

        LogClosing(logger, handle.SessionId, close.WorkloadId, close.Reason);
        await EndAsync(handle, close.Reason, close.Cause, cancellationToken).ConfigureAwait(false);
        return true;
    }

    internal WorkloadSessionInfo[] ReadHere(Guid? instanceId)
    {
        lock (gate)
        {
            return [.. local.Values.Select(session => session.Handle.Info).Where(session => instanceId is null || session.InstanceId == instanceId)];
        }
    }

    internal async ValueTask<WorkloadCommandAwaitOutcome> SendHereAsync(
        Guid instanceId, AdapterCommand command, TimeSpan? awaitResponseFor, CancellationToken cancellationToken)
    {
        if (LocalHandle(instanceId) is not { } handle)
        {
            return WorkloadCommandAwaitOutcome.NoSession;
        }

        if (awaitResponseFor is not { } timeout)
        {
            return await handle.SendCommandAsync(command, cancellationToken).ConfigureAwait(false)
                ? WorkloadCommandAwaitOutcome.Sent
                : WorkloadCommandAwaitOutcome.SendFailed;
        }

        using var waiter = commandAwaiter.RegisterWaiter(instanceId, command.CorrelationId);
        return await handle.SendCommandAsync(command, cancellationToken).ConfigureAwait(false)
            ? await AwaitResponseAsync(waiter.Completion, timeout, handle.ClosingToken, cancellationToken).ConfigureAwait(false)
            : WorkloadCommandAwaitOutcome.SendFailed;
    }

    private async ValueTask<WorkloadCommandAwaitOutcome> RouteAsync(
        Guid instanceId, AdapterCommand command, TimeSpan? awaitResponseFor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return await LocateAsync(instanceId, cancellationToken).ConfigureAwait(false) switch
        {
            AdapterSessionLocation.Here =>
                await SendHereAsync(instanceId, command, awaitResponseFor, cancellationToken).ConfigureAwait(false),
            AdapterSessionLocation.At holder =>
                await SendThroughAsync(holder.ReplicaId, new SendAdapterCommand(instanceId, command, awaitResponseFor), cancellationToken).ConfigureAwait(false),
            _ => WorkloadCommandAwaitOutcome.NoSession,
        };
    }

    private async ValueTask<WorkloadCommandAwaitOutcome> SendThroughAsync(
        string replicaId, SendAdapterCommand command, CancellationToken cancellationToken)
    {
        var timeout = (command.AwaitResponseFor ?? options.Value.CommandTimeout) + AnswerMargin;
        try
        {
            return await requests.AskAsync<SendAdapterCommand, WorkloadCommandAwaitOutcome>(replicaId, command, timeout, cancellationToken).ConfigureAwait(false) switch
            {
                ReplicaAnswer<WorkloadCommandAwaitOutcome>.Answered answer => answer.Value,
                ReplicaAnswer<WorkloadCommandAwaitOutcome>.Gone => WorkloadCommandAwaitOutcome.NoSession,
                _ => WorkloadCommandAwaitOutcome.Timeout,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WorkloadCommandAwaitOutcome.NoSession;
        }
    }

    private async ValueTask<WorkloadCommandAwaitOutcome> AwaitResponseAsync(
        Task<AdapterCommandResponse> response, TimeSpan timeout, CancellationToken sessionClosing, CancellationToken cancellationToken)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionClosing);
        try
        {
            return WorkloadCommandAwaitOutcome.Completed(await response.WaitAsync(timeout, time, ended.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ended.IsCancellationRequested)
        {
            return WorkloadCommandAwaitOutcome.NoSession;
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            return WorkloadCommandAwaitOutcome.Timeout;
        }
    }

    private async Task TellGrainAsync(LocalSession session)
    {
        var handle = session.Handle;
        HeldAdapterSession? superseded = null;
        await RepeatAsync(async grain => superseded = await grain.OpenAsync(HeldHere(handle)).ConfigureAwait(false)).ConfigureAwait(false);
        if (superseded is not null)
        {
            LogMovedAway(logger, handle.InstanceId, superseded.SessionId, superseded.ReplicaId);
            await CloseAtAsync(
                superseded.ReplicaId,
                new CloseAdapterSession(
                    handle.InstanceId, superseded.SessionId, "superseded by a newer session on another replica", WorkloadSessionDisconnectCause.Superseded),
                stopping.Token).ConfigureAwait(false);
        }

        await session.Left.Task.ConfigureAwait(false);
        await RepeatAsync(grain => grain.CloseAsync(handle.SessionId)).ConfigureAwait(false);

        async Task RepeatAsync(Func<IAdapterSessionGrain, Task> tell)
        {
            while (true)
            {
                try
                {
                    await tell(GrainOf(handle.InstanceId)).ConfigureAwait(false);
                    return;
                }
                catch (Exception exception)
                {
                    LogNotTold(logger, exception, handle.InstanceId, handle.SessionId);
                }

                await Task.Delay(RetryDelay, time, stopping.Token).ConfigureAwait(false);
            }
        }
    }

    private HeldAdapterSession HeldHere(IWorkloadSessionHandle handle)
    {
        var self = replicas.Self;
        return new HeldAdapterSession(self.ReplicaId, self.StartedAt, handle.SessionId, handle.Info.ConnectedAtUtc);
    }

    private async Task<bool> CloseAtAsync(string replicaId, CloseAdapterSession close, CancellationToken cancellationToken) =>
        replicaId == replicas.Self.ReplicaId
            ? await CloseHereAsync(close, cancellationToken).ConfigureAwait(false)
            : await requests.AskAsync<CloseAdapterSession, bool>(replicaId, close, AnswerMargin, cancellationToken).ConfigureAwait(false)
                is ReplicaAnswer<bool>.Answered { Value: true };

    private async Task<WorkloadSessionInfo[]> ReadAsync(string replicaId, Guid? instanceId, CancellationToken cancellationToken) =>
        await requests.AskAsync<ReadAdapterSessions, WorkloadSessionInfo[]>(
                replicaId, new ReadAdapterSessions(instanceId), AnswerWait, cancellationToken).ConfigureAwait(false)
            is ReplicaAnswer<WorkloadSessionInfo[]>.Answered { Value: var sessions }
            ? sessions
            : [];

    private IAdapterSessionGrain GrainOf(Guid instanceId) => cluster.Grains.GetGrain<IAdapterSessionGrain>(instanceId);

    private IWorkloadSessionHandle? LocalHandle(Guid instanceId)
    {
        lock (gate)
        {
            return local.GetValueOrDefault(instanceId)?.Handle;
        }
    }

    private IWorkloadSessionHandle? Take(Guid instanceId, Guid? sessionId)
    {
        LocalSession? taken;
        lock (gate)
        {
            if (!local.TryGetValue(instanceId, out taken) || (sessionId is not null && taken.Handle.SessionId != sessionId))
            {
                return null;
            }

            local.Remove(instanceId);
        }

        taken.Left.TrySetResult();
        return taken.Handle;
    }

    private async ValueTask EndAsync(
        IWorkloadSessionHandle handle, string reason, WorkloadSessionDisconnectCause? cause, CancellationToken cancellationToken)
    {
        Announce(LocalSessionClosed, handle.Info);
        try
        {
            await handle.CloseAsync(reason, cause, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogCloseFailed(logger, exception, handle.SessionId, handle.InstanceId);
        }
    }

    private void Announce(Action<WorkloadSessionInfo>? listeners, WorkloadSessionInfo session)
    {
        foreach (var listener in Delegate.EnumerateInvocationList(listeners))
        {
            try
            {
                listener(session);
            }
            catch (Exception exception)
            {
                LogListenerFailed(logger, exception, session.SessionId, session.InstanceId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload session {OldSessionId} of instance {InstanceId} is replaced by {NewSessionId}.")]
    private static partial void LogReplaced(ILogger logger, Guid oldSessionId, Guid newSessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload instance {InstanceId} has a newer session; closing its session {SessionId} on replica {ReplicaId}.")]
    private static partial void LogMovedAway(ILogger logger, Guid instanceId, Guid sessionId, string replicaId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Where the session of workload instance {InstanceId} is could not be read; it counts as not known.")]
    private static partial void LogNotLocated(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The cluster could not be told about session {SessionId} of workload instance {InstanceId}; it is told again in 5 s.")]
    private static partial void LogNotTold(ILogger logger, Exception exception, Guid instanceId, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Closing workload session {SessionId} of instance {InstanceId}: {Reason}.")]
    private static partial void LogClosing(ILogger logger, Guid sessionId, Guid instanceId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workload session {SessionId} of instance {InstanceId} could not be closed cleanly.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, Guid sessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A listener failed on the change of workload session {SessionId} for instance {InstanceId}.")]
    private static partial void LogListenerFailed(ILogger logger, Exception exception, Guid sessionId, Guid instanceId);

    private sealed record LocalSession(IWorkloadSessionHandle Handle)
    {
        public TaskCompletionSource Left { get; } = new();
    }
}
