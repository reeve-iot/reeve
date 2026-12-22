using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

internal sealed partial class WorkloadSessionRegistry(
    IBackendReplicas replicas,
    IReplicaRequests requests,
    IClusterBus bus,
    IWorkloadCommandAwaiter commandAwaiter,
    IOptions<WorkloadGatewayOptions> options,
    TimeProvider time,
    ILogger<WorkloadSessionRegistry> logger) : IWorkloadSessionRegistry, IWorkloadSessionTerminator
{
    internal static readonly TimeSpan QuestionWait = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan AnswerMargin = TimeSpan.FromSeconds(5);

    private readonly Lock gate = new();
    private readonly Dictionary<Guid, IWorkloadSessionHandle> local = [];
    private long version;

    public event Action<WorkloadSessionInfo>? LocalSessionOpened;

    public event Action<WorkloadSessionInfo>? LocalSessionClosed;

    internal AdapterSessionLists Others { get; } = new(replicas);

    public async ValueTask<AdapterSessionLocation> LocateAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var (session, everyReplicaAnswered) = await FindAsync(instanceId, cancellationToken).ConfigureAwait(false);
        return session switch
        {
            not null when session.ReplicaId == replicas.Self.ReplicaId => new AdapterSessionLocation.Here(),
            not null => new AdapterSessionLocation.At(session.ReplicaId),
            null when everyReplicaAnswered => new AdapterSessionLocation.Nowhere(),
            null => new AdapterSessionLocation.NotKnownYet(),
        };
    }

    public async ValueTask<bool> IsOnlineAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        await GetSessionAsync(instanceId, cancellationToken).ConfigureAwait(false) is not null;

    public async ValueTask<WorkloadSessionInfo?> GetSessionAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        (await FindAsync(instanceId, cancellationToken).ConfigureAwait(false)).Held?.Session;

    public async ValueTask<IReadOnlyList<WorkloadSessionInfo>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await WaitForAnswersAsync(cancellationToken).ConfigureAwait(false);
        WorkloadSessionInfo[] own;
        lock (gate)
        {
            own = [.. local.Values.Select(handle => handle.Info)];
        }

        return [.. own.Concat(Others.Sessions.Select(remote => remote.Session))
            .GroupBy(session => session.InstanceId)
            .Select(sessions => sessions.MaxBy(session => session.ConnectedAtUtc)!)];
    }

    public async ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);

        IWorkloadSessionHandle? replaced;
        lock (gate)
        {
            local.Remove(handle.InstanceId, out replaced);
            local[handle.InstanceId] = handle;
        }

        Announce(LocalSessionOpened, handle.Info);
        if (replaced is not null)
        {
            LogReplaced(logger, replaced.SessionId, handle.SessionId, handle.InstanceId);
            await EndAsync(replaced, "superseded by a newer session", WorkloadSessionDisconnectCause.Superseded, cancellationToken)
                .ConfigureAwait(false);
        }

        return handle.Info;
    }

    public ValueTask<bool> RemoveAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (Take(instanceId, handle => handle.SessionId == sessionId) is not { } removed)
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
        var connectedElsewhere = Others.Newest(instanceId) is not null;
        var closed = await CloseLocalAsync(instanceId, reason, cancellationToken).ConfigureAwait(false);
        await bus.PublishAsync(
            ClusterChannels.GatewaySessionTerminate, new WorkloadSessionTerminateNudge(instanceId, reason), cancellationToken).ConfigureAwait(false);
        return closed || connectedElsewhere;
    }

    internal async Task<bool> CloseLocalAsync(Guid instanceId, string reason, CancellationToken cancellationToken)
    {
        if (Take(instanceId, _ => true) is not { } handle)
        {
            return false;
        }

        LogClosing(logger, handle.SessionId, instanceId, reason);
        await EndAsync(handle, reason, null, cancellationToken).ConfigureAwait(false);
        return true;
    }

    internal async Task CloseSupersededAsync(AdapterSessionList list, CancellationToken cancellationToken)
    {
        if (list.OpenedSessionId is { } openedId
            && list.Sessions.FirstOrDefault(session => session.SessionId == openedId) is { } opened
            && Take(opened.InstanceId, handle => handle.Info.ConnectedAtUtc <= opened.ConnectedAtUtc) is { } superseded)
        {
            LogMovedAway(logger, opened.InstanceId, list.ReplicaId, superseded.SessionId);
            await EndAsync(superseded, "superseded by a newer session on another replica", WorkloadSessionDisconnectCause.Superseded, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    internal AdapterSessionList ListLocal(Guid? openedSessionId = null)
    {
        var self = replicas.Self;
        lock (gate)
        {
            return new AdapterSessionList(
                self.ReplicaId, self.StartedAt, ++version, [.. local.Values.Select(handle => AdapterSessionEntry.From(handle.Info))], openedSessionId);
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
                await SendThroughAsync(holder.ReplicaId, SendAdapterCommand.From(instanceId, command, awaitResponseFor), cancellationToken).ConfigureAwait(false),
            _ => WorkloadCommandAwaitOutcome.NoSession,
        };
    }

    private async ValueTask<WorkloadCommandAwaitOutcome> SendThroughAsync(
        string replicaId, SendAdapterCommand command, CancellationToken cancellationToken)
    {
        var timeout = (command.AwaitResponseFor ?? options.Value.CommandTimeout) + AnswerMargin;
        try
        {
            return await requests.AskAsync<SendAdapterCommand, AdapterCommandAnswer>(replicaId, command, timeout, cancellationToken).ConfigureAwait(false) switch
            {
                ReplicaAnswer<AdapterCommandAnswer>.Answered answer => answer.Value.ToOutcome(),
                ReplicaAnswer<AdapterCommandAnswer>.Gone => WorkloadCommandAwaitOutcome.NoSession,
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

    private async ValueTask<(HeldAdapterSession? Held, bool EveryReplicaAnswered)> FindAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (Find(instanceId) is { } known)
        {
            return (known, true);
        }

        await WaitForAnswersAsync(cancellationToken).ConfigureAwait(false);
        var everyReplicaAnswered = Others.IsComplete;
        return (Find(instanceId), everyReplicaAnswered);
    }

    private HeldAdapterSession? Find(Guid instanceId)
    {
        var own = LocalHandle(instanceId)?.Info;
        var remote = Others.Newest(instanceId);
        return own is not null && !(remote?.Session.ConnectedAtUtc > own.ConnectedAtUtc)
            ? new HeldAdapterSession(replicas.Self.ReplicaId, own)
            : remote;
    }

    private async ValueTask WaitForAnswersAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Others.OpenQuestions.WaitAsync(QuestionWait, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private IWorkloadSessionHandle? LocalHandle(Guid instanceId)
    {
        lock (gate)
        {
            return local.GetValueOrDefault(instanceId);
        }
    }

    private IWorkloadSessionHandle? Take(Guid instanceId, Func<IWorkloadSessionHandle, bool> condition)
    {
        lock (gate)
        {
            return local.TryGetValue(instanceId, out var handle) && condition(handle) && local.Remove(instanceId) ? handle : null;
        }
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload instance {InstanceId} reconnected on replica {ReplicaId}; closing its older session {SessionId} here.")]
    private static partial void LogMovedAway(ILogger logger, Guid instanceId, string replicaId, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Closing workload session {SessionId} of instance {InstanceId}: {Reason}.")]
    private static partial void LogClosing(ILogger logger, Guid sessionId, Guid instanceId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workload session {SessionId} of instance {InstanceId} could not be closed cleanly.")]
    private static partial void LogCloseFailed(ILogger logger, Exception exception, Guid sessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A listener failed on the change of workload session {SessionId} for instance {InstanceId}.")]
    private static partial void LogListenerFailed(ILogger logger, Exception exception, Guid sessionId, Guid instanceId);
}
