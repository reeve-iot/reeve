using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed partial class RedisWorkloadSessionRegistry : IWorkloadSessionRegistry, IWorkloadSessionTerminator,
    IWorkloadLocalSessionEvacuator, IWorkloadCommandResponseHandler
{
    private readonly IWorkloadPresenceStore _presence;
    private readonly IReplicaIdentity _replica;
    private readonly IWorkloadClusterBus _bus;
    private readonly IWorkloadPresenceNotifier _notifier;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IWorkloadClock _clock;
    private readonly IWorkloadCommandAwaiter _commandAwaiter;
    private readonly WorkloadGatewayOptions _options;
    private readonly ILogger<RedisWorkloadSessionRegistry> _logger;

    private readonly ConcurrentDictionary<Guid, IWorkloadSessionHandle> _localSessions = new();

    private readonly ConcurrentDictionary<Guid, int> _orphanStrikes = new();
    private const int OrphanStrikesToClose = 2;

    internal const string SessionLostErrorCode = "reeve.session_lost";

    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _commandCompletions = new();

    private readonly ConcurrentDictionary<Guid, Guid> _unwrittenPresence = new();

    private readonly int _heartbeatSeconds = HeartbeatPolicy.DefaultHeartbeatSeconds;

    public RedisWorkloadSessionRegistry(
        IWorkloadPresenceStore presence,
        IReplicaIdentity replica,
        IWorkloadClusterBus bus,
        IWorkloadPresenceNotifier notifier,
        IServiceScopeFactory scopeFactory,
        IWorkloadClock clock,
        IWorkloadCommandAwaiter commandAwaiter,
        IOptions<WorkloadGatewayOptions> options,
        ILogger<RedisWorkloadSessionRegistry> logger)
    {
        _presence = presence;
        _replica = replica;
        _bus = bus;
        _notifier = notifier;
        _scopeFactory = scopeFactory;
        _clock = clock;
        _commandAwaiter = commandAwaiter;
        _options = options.Value;
        _logger = logger;
    }

    public string ReplicaId => _replica.ReplicaId;

    public event Action<WorkloadSessionInfo>? LocalSessionOpened;

    public event Action<WorkloadSessionInfo>? LocalSessionClosed;

    public async ValueTask<AdapterSessionLocation> LocateAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        WorkloadPresenceEntry? entry;
        try
        {
            entry = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogLocationReadFaulted(_logger, ex, instanceId);
            return new AdapterSessionLocation.NotKnownYet();
        }

        if (entry is null)
        {
            return new AdapterSessionLocation.Nowhere();
        }

        return string.Equals(entry.ReplicaId, _replica.ReplicaId, StringComparison.Ordinal)
            ? new AdapterSessionLocation.Here()
            : new AdapterSessionLocation.At(entry.ReplicaId);
    }

    private void Announce(Action<WorkloadSessionInfo>? handlers, WorkloadSessionInfo session)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(session);
            }
            catch (Exception ex)
            {
                LogSessionListenerFailed(_logger, ex, session.SessionId, session.InstanceId);
            }
        }
    }

    public async ValueTask<bool> IsOnlineAsync(Guid instanceId, CancellationToken cancellationToken = default)
        => await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false) is not null;

    public async ValueTask<WorkloadSessionInfo?> GetSessionAsync(Guid instanceId, CancellationToken cancellationToken = default)
        => (await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false))?.ToSessionInfo();

    public async ValueTask<IReadOnlyList<WorkloadSessionInfo>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var all = await _presence.GetAllAsync(cancellationToken).ConfigureAwait(false);
            return all.Select(e => e.ToSessionInfo()).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to enumerate workload presence entries.");
            return [];
        }
    }

    public async ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);

        IWorkloadSessionHandle? superseded = null;
        _localSessions.AddOrUpdate(
            handle.InstanceId,
            _ => handle,
            (_, existing) =>
            {
                if (!ReferenceEquals(existing, handle))
                {
                    superseded = existing;
                }

                return handle;
            });

        Announce(LocalSessionOpened, handle.Info);
        if (superseded is not null)
        {
            Announce(LocalSessionClosed, superseded.Info);
            LogSupersedingLocalSession(_logger, superseded.SessionId, handle.SessionId, handle.InstanceId);
            await SafeCloseAsync(superseded, "superseded by a newer session", WorkloadSessionDisconnectCause.Superseded, cancellationToken).ConfigureAwait(false);
        }

        WorkloadPresenceEntry? prior;
        try
        {
            prior = await _presence.TryGetAsync(handle.InstanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Presence read faulted while registering workload session {SessionId} for instance {InstanceId}; a prior owner on another replica closes its socket as an orphan.", handle.SessionId, handle.InstanceId);
            prior = null;
        }

        if (prior is not null
            && prior.SessionId != handle.SessionId
            && !string.Equals(prior.ReplicaId, _replica.ReplicaId, StringComparison.Ordinal))
        {
            LogNudgingPriorOwner(_logger, handle.InstanceId, _replica.ReplicaId, prior.ReplicaId, prior.SessionId);
            await _bus.PublishAsync(
                ClusterChannels.GatewaySessionTerminate,
                new WorkloadSessionTerminateNudge(handle.InstanceId, "superseded by a newer session on another replica", Superseded: true),
                cancellationToken).ConfigureAwait(false);
        }

        var entry = WorkloadPresenceEntry.FromHandle(handle, _replica.ReplicaId, _heartbeatSeconds);
        try
        {
            await _presence.UpsertAsync(entry, cancellationToken).ConfigureAwait(false);
            _unwrittenPresence.TryRemove(handle.InstanceId, out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _unwrittenPresence[handle.InstanceId] = handle.SessionId;
            _logger.LogWarning(ex, "Presence write faulted while registering workload session {SessionId} for instance {InstanceId}; its heartbeat writes the entry once the store answers.", handle.SessionId, handle.InstanceId);
        }

        await _notifier.EmitAsync(
            new WorkloadPresenceEvent(
                WorkloadPresenceEventKind.SessionEstablished,
                handle.InstanceId,
                handle.SessionId,
                _replica.ReplicaId,
                handle.Info.SpecHash,
                handle.Info.AppVersion,
                _clock.UtcNow),
            cancellationToken).ConfigureAwait(false);

        return entry.ToSessionInfo();
    }

    public async ValueTask FlushPendingCommandsAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        try
        {
            await DeliverPendingForLocalSessionAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to flush pending commands for instance {InstanceId}; the awaiter's poll is the backstop.", instanceId);
        }
    }

    public async ValueTask TouchAsync(Guid instanceId, Guid sessionId, DateTimeOffset activityUtc, CancellationToken cancellationToken = default)
    {
        var entry = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            await TryWriteUnwrittenPresenceAsync(instanceId, sessionId, activityUtc, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (entry.SessionId != sessionId || activityUtc <= entry.LastHeartbeatUtc)
        {
            return;
        }

        await _presence.UpsertIfSessionAsync(entry with { LastHeartbeatUtc = activityUtc }, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<bool> TryWriteUnwrittenPresenceAsync(Guid instanceId, Guid sessionId, DateTimeOffset activityUtc,
        CancellationToken cancellationToken)
    {
        if (!_unwrittenPresence.TryGetValue(instanceId, out var unwritten) || unwritten != sessionId
            || !_localSessions.TryGetValue(instanceId, out var handle) || handle.SessionId != sessionId)
        {
            return false;
        }

        var entry = WorkloadPresenceEntry.FromHandle(handle, _replica.ReplicaId, _heartbeatSeconds) with { LastHeartbeatUtc = activityUtc };
        try
        {
            if (!await _presence.TryCreateAsync(entry, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogPresenceWriteRetry(_logger, ex, sessionId, instanceId);
            return false;
        }

        ForgetUnwrittenPresence(instanceId, sessionId);
        LogPresenceWrittenLate(_logger, sessionId, instanceId);
        return true;
    }

    private void ForgetUnwrittenPresence(Guid instanceId, Guid sessionId)
        => ((ICollection<KeyValuePair<Guid, Guid>>)_unwrittenPresence).Remove(new KeyValuePair<Guid, Guid>(instanceId, sessionId));

    public async ValueTask<bool> RemoveAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        ForgetUnwrittenPresence(instanceId, sessionId);
        if (_localSessions.TryGetValue(instanceId, out var handle) && handle.SessionId == sessionId)
        {
            _orphanStrikes.TryRemove(instanceId, out _);
            if (((ICollection<KeyValuePair<Guid, IWorkloadSessionHandle>>)_localSessions)
                .Remove(new KeyValuePair<Guid, IWorkloadSessionHandle>(instanceId, handle)))
            {
                Announce(LocalSessionClosed, handle.Info);
            }
        }

        await FailCommandsSentToAsync(instanceId, sessionId).ConfigureAwait(false);

        var removed = await _presence.RemoveIfSessionAsync(instanceId, sessionId, cancellationToken).ConfigureAwait(false);
        if (removed)
        {
            await _notifier.EmitAsync(
                new WorkloadPresenceEvent(
                    WorkloadPresenceEventKind.SessionClosed,
                    instanceId,
                    sessionId,
                    _replica.ReplicaId,
                    SpecHash: null,
                    AppVersion: null,
                    _clock.UtcNow),
                cancellationToken).ConfigureAwait(false);
        }

        return removed;
    }

    private async ValueTask<bool> LocalSendGatePassesAsync(Guid instanceId, IWorkloadSessionHandle handle, CancellationToken cancellationToken)
    {
        WorkloadPresenceEntry? entry;
        try
        {
            entry = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Presence read faulted while gating a local send for instance {InstanceId}; preferring the held socket (a fault is not a confirmed migration).", instanceId);
            return true;
        }

        return entry is not null
            && string.Equals(entry.ReplicaId, _replica.ReplicaId, StringComparison.Ordinal)
            && entry.SessionId == handle.SessionId;
    }

    public async ValueTask<WorkloadCommandDispatch> SendCommandAsync(Guid instanceId, AdapterCommand command, CancellationToken cancellationToken = default)
    {
        if (_localSessions.TryGetValue(instanceId, out var local)
            && await LocalSendGatePassesAsync(instanceId, local, cancellationToken).ConfigureAwait(false))
        {
            var sent = await local.SendCommandAsync(command, cancellationToken).ConfigureAwait(false);
            return sent ? WorkloadCommandDispatch.Delivered : WorkloadCommandDispatch.SendFailed;
        }

        var entry = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            return WorkloadCommandDispatch.NoSession;
        }

        return await RouteRemoteCommandAsync(instanceId, command, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<WorkloadCommandAwaitOutcome> SendCommandAndAwaitAsync(
        Guid instanceId, AdapterCommand command, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (_localSessions.TryGetValue(instanceId, out var local)
            && await LocalSendGatePassesAsync(instanceId, local, cancellationToken).ConfigureAwait(false))
        {
            using var waiter = _commandAwaiter.RegisterWaiter(instanceId, command.CorrelationId);

            var sent = await local.SendCommandAsync(command, cancellationToken).ConfigureAwait(false);
            if (!sent)
            {
                return WorkloadCommandAwaitOutcome.SendFailed;
            }

            return await AwaitCorrelatedResponseAsync(waiter.Completion, timeout, local.ClosingToken, cancellationToken).ConfigureAwait(false);
        }

        return await RouteRemoteCommandAndAwaitAsync(instanceId, command, timeout, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<WorkloadCommandAwaitOutcome> AwaitCorrelatedResponseAsync(
        Task<AdapterCommandResponse> completion, TimeSpan timeout, CancellationToken sessionClosing, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionClosing);
        if (timeout > TimeSpan.Zero)
        {
            timeoutCts.CancelAfter(timeout);
        }

        try
        {
            return WorkloadCommandAwaitOutcome.Completed(await completion.WaitAsync(timeoutCts.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || sessionClosing.IsCancellationRequested)
        {
            return WorkloadCommandAwaitOutcome.NoSession;
        }
        catch (OperationCanceledException)
        {
            return WorkloadCommandAwaitOutcome.Timeout;
        }
    }

    private async ValueTask<WorkloadCommandDispatch> RouteRemoteCommandAsync(Guid instanceId, AdapterCommand command, CancellationToken cancellationToken)
    {
        var row = await CreateCommandRowAsync(instanceId, command, _options.CommandTimeout, cancellationToken).ConfigureAwait(false);
        var final = await AwaitOrFailAsync(row, null, untilSent: true, cancellationToken).ConfigureAwait(false);
        await ScrubCommandAsync(row.Id).ConfigureAwait(false);
        return final is WorkloadCommandState.Delivered or WorkloadCommandState.Succeeded
            ? WorkloadCommandDispatch.Delivered
            : WorkloadCommandDispatch.SendFailed;
    }

    private async ValueTask<WorkloadCommandAwaitOutcome> RouteRemoteCommandAndAwaitAsync(
        Guid instanceId, AdapterCommand command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var entry = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            return WorkloadCommandAwaitOutcome.NoSession;
        }

        var row = await CreateCommandRowAsync(instanceId, command, timeout, cancellationToken).ConfigureAwait(false);
        var correlationId = row.CorrelationId;
        var final = await AwaitOrFailAsync(row, timeout, untilSent: false, cancellationToken).ConfigureAwait(false);

        try
        {
            if (final == WorkloadCommandState.TimedOut)
            {
                return WorkloadCommandAwaitOutcome.Timeout;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return WorkloadCommandAwaitOutcome.NoSession;
            }

            WorkloadCommand? completed;
            await using (var scope = _scopeFactory.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IWorkloadCommandStore>();
                completed = await store.GetAsync(row.Id, cancellationToken).ConfigureAwait(false);
            }

            if (final == WorkloadCommandState.Failed && completed?.ErrorCode == SessionLostErrorCode)
            {
                return WorkloadCommandAwaitOutcome.NoSession;
            }

            var succeeded = final == WorkloadCommandState.Succeeded;
            return WorkloadCommandAwaitOutcome.Completed(new AdapterCommandResponse(
                correlationId,
                Success: succeeded,
                ErrorCode: succeeded ? null : completed?.ErrorCode,
                ErrorMessage: succeeded ? null : completed?.Error,
                PayloadJson: completed?.ResponseJson));
        }
        finally
        {
            await ScrubCommandAsync(row.Id).ConfigureAwait(false);
        }
    }

    private async ValueTask<WorkloadCommand> CreateCommandRowAsync(
        Guid instanceId, AdapterCommand command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var correlationId = command.CorrelationId == Guid.Empty ? Guid.NewGuid() : command.CorrelationId;
        var now = _clock.UtcNow;
        var deliverBy = now + timeout;
        if (command.ExpiresAtUtc is { } expires && expires < deliverBy)
        {
            deliverBy = expires;
        }

        var row = WorkloadCommand.Create(
            Guid.NewGuid(), instanceId, command.CommandKind, correlationId, command.PayloadJson, now, deliverBy);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkloadCommandStore>();
        await store.CreateAsync(row, cancellationToken).ConfigureAwait(false);
        return row;
    }

    private async ValueTask<WorkloadCommandState> AwaitOrFailAsync(
        WorkloadCommand row, TimeSpan? timeout, bool untilSent, CancellationToken cancellationToken)
    {
        try
        {
            await _bus.PublishAsync(
                ClusterChannels.GatewayCommandNudge,
                new WorkloadCommandNudge(row.InstanceId, row.Id, row.CorrelationId),
                cancellationToken).ConfigureAwait(false);

            return await AwaitCommandCompletionAsync(row.Id, cancellationToken, timeout, untilSent).ConfigureAwait(false);
        }
        catch
        {
            await FailAbandonedCommandAsync(row.Id).ConfigureAwait(false);
            throw;
        }
    }

    private async Task FailCommandsSentToAsync(Guid instanceId, Guid sessionId)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkloadCommandStore>();
            await store.FailSentToSessionAsync(
                instanceId, sessionId, "The adapter's session closed before it answered.", SessionLostErrorCode, _clock.UtcNow,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fail the cross-replica commands sent to closed workload session {SessionId} of instance {InstanceId}; their callers wait out their timeout.", sessionId, instanceId);
        }
    }

    private async Task ScrubCommandAsync(Guid commandId)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkloadCommandStore>();
            await store.ScrubAsync(commandId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not scrub the payload of cross-replica command {CommandId}; the retention sweep removes it.", commandId);
        }
    }

    private async Task FailAbandonedCommandAsync(Guid commandId)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkloadCommandStore>();
            var row = await store.GetAsync(commandId, CancellationToken.None).ConfigureAwait(false);
            if (row is { IsCompleted: false })
            {
                row.Fail("The caller cancelled the command.", _clock.UtcNow);
                await store.UpdateAsync(row, CancellationToken.None).ConfigureAwait(false);
            }

            await store.ScrubAsync(commandId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fail cancelled cross-replica command {CommandId}; the retention sweep removes it.", commandId);
        }
    }

    private readonly record struct CommandPoll(WorkloadCommandState? Final, bool Retry, WorkloadCommand? Row);

    private async ValueTask<CommandPoll> PollCommandAsync(
        Guid commandId, bool untilSent, DateTimeOffset deadline, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkloadCommandStore>();
        var row = await store.GetAsync(commandId, cancellationToken).ConfigureAwait(false);

        if (row is null)
        {
            return new CommandPoll(WorkloadCommandState.Failed, false, null);
        }

        if (untilSent && row.SentToSessionId is not null)
        {
            if (!row.IsCompleted)
            {
                row.CompleteWithResponse(true, null, null, _clock.UtcNow);
                await store.UpdateAsync(row, cancellationToken).ConfigureAwait(false);
            }

            return new CommandPoll(WorkloadCommandState.Delivered, false, null);
        }

        if (row.IsCompleted)
        {
            return new CommandPoll(row.State, false, null);
        }

        if (_clock.UtcNow >= deadline)
        {
            row.TimeOut(_clock.UtcNow);
            if (!await store.UpdateAsync(row, cancellationToken).ConfigureAwait(false))
            {
                return new CommandPoll(null, true, null);
            }

            _logger.LogWarning(
                "Cross-replica command {CommandId} for instance {InstanceId} timed out after {Timeout}.",
                commandId, row.InstanceId, timeout);
            return new CommandPoll(WorkloadCommandState.TimedOut, false, null);
        }

        return new CommandPoll(null, false, row);
    }

    private async ValueTask<WorkloadCommandState> AwaitCommandCompletionAsync(
        Guid commandId, CancellationToken cancellationToken, TimeSpan? timeoutOverride = null, bool untilSent = false)
    {
        var timeout = timeoutOverride ?? _options.CommandTimeout;
        var deadline = _clock.UtcNow + timeout;
        var poll = _options.CommandPollInterval;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _commandCompletions[commandId] = completion;

        try
        {
            while (true)
            {
                var polled = await PollCommandAsync(commandId, untilSent, deadline, timeout, cancellationToken).ConfigureAwait(false);
                if (polled.Final is { } final)
                {
                    return final;
                }

                if (polled.Retry)
                {
                    continue;
                }

                var row = polled.Row!;

                if (row.State == WorkloadCommandState.Pending)
                {
                    await _bus.PublishAsync(
                        ClusterChannels.GatewayCommandNudge,
                        new WorkloadCommandNudge(row.InstanceId, row.Id, row.CorrelationId),
                        cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    await completion.Task.WaitAsync(poll, cancellationToken).ConfigureAwait(false);
                    completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _commandCompletions[commandId] = completion;
                }
                catch (TimeoutException)
                {
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await FailAbandonedCommandAsync(commandId).ConfigureAwait(false);
            return WorkloadCommandState.Failed;
        }
        finally
        {
            _commandCompletions.TryRemove(commandId, out _);
        }
    }

    public Task OnCommandCompletedAsync(WorkloadCommandCompletedNudge nudge, CancellationToken cancellationToken)
    {
        if (_commandCompletions.TryGetValue(nudge.CommandId, out var completion))
        {
            completion.TrySetResult();
        }

        return Task.CompletedTask;
    }

    private async Task SignalCommandCompletedAsync(WorkloadCommand row, CancellationToken cancellationToken)
    {
        if (_commandCompletions.TryGetValue(row.Id, out var local))
        {
            local.TrySetResult();
        }

        await _bus.PublishAsync(
            ClusterChannels.GatewayCommandCompleted,
            new WorkloadCommandCompletedNudge(row.InstanceId, row.Id, row.CorrelationId),
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> SendFrameAsync(Guid instanceId, SessionEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (_localSessions.TryGetValue(instanceId, out var local))
        {
            WorkloadPresenceEntry? owner;
            try
            {
                owner = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Presence read faulted while gating a local frame send for instance {InstanceId}; preferring the held socket.", instanceId);
                return await local.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
            }

            if (owner is not null && !string.Equals(owner.ReplicaId, _replica.ReplicaId, StringComparison.Ordinal))
            {
                await _bus.PublishAsync(
                    ClusterChannels.GatewayFrameNudge,
                    new WorkloadFrameNudge(instanceId, SessionProtocol.Serialize(envelope)),
                    cancellationToken).ConfigureAwait(false);
                return true;
            }

            return await local.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        }

        var entry = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            return false;
        }

        await _bus.PublishAsync(
            ClusterChannels.GatewayFrameNudge,
            new WorkloadFrameNudge(instanceId, SessionProtocol.Serialize(envelope)),
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<bool> TerminateAsync(Guid instanceId, string reason, CancellationToken cancellationToken = default)
    {
        var entry = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);

        await _presence.RemoveAsync(instanceId, cancellationToken).ConfigureAwait(false);

        var closedLocal = await CloseLocalAsync(instanceId, reason, null, cancellationToken).ConfigureAwait(false);

        if (!closedLocal && entry is not null && !string.Equals(entry.ReplicaId, _replica.ReplicaId, StringComparison.Ordinal))
        {
            await _bus.PublishAsync(
                ClusterChannels.GatewaySessionTerminate,
                new WorkloadSessionTerminateNudge(instanceId, reason),
                cancellationToken).ConfigureAwait(false);
        }

        if (entry is not null)
        {
            await _notifier.EmitAsync(
                new WorkloadPresenceEvent(
                    WorkloadPresenceEventKind.SessionClosed,
                    instanceId,
                    entry.SessionId,
                    _replica.ReplicaId,
                    SpecHash: null,
                    AppVersion: null,
                    _clock.UtcNow),
                cancellationToken).ConfigureAwait(false);
        }

        return entry is not null || closedLocal;
    }

    public async ValueTask<bool> EvacuateLocalAsync(Guid instanceId, string reason, CancellationToken cancellationToken = default)
        => await CloseLocalAsync(instanceId, reason, null, cancellationToken, askToReconnect: true).ConfigureAwait(false);

    private async ValueTask<bool> CloseLocalAsync(Guid instanceId, string reason, WorkloadSessionDisconnectCause? cause,
        CancellationToken cancellationToken, bool askToReconnect = false)
    {
        _orphanStrikes.TryRemove(instanceId, out _);
        if (!_localSessions.TryRemove(instanceId, out var handle))
        {
            return false;
        }

        ForgetUnwrittenPresence(instanceId, handle.SessionId);
        Announce(LocalSessionClosed, handle.Info);

        LogForceClosing(_logger, handle.SessionId, instanceId, reason);
        if (askToReconnect)
        {
            await SafeSendReconnectAsync(handle, reason, cancellationToken).ConfigureAwait(false);
        }

        await SafeCloseAsync(handle, reason, cause, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>How long an evacuation waits to hand the session its CLOSE frame before it closes the socket anyway.</summary>
    internal TimeSpan ReconnectFrameTimeout { get; set; } = TimeSpan.FromSeconds(2);

    // A CLOSE frame ahead of the socket close tells the sidecar this is a deliberate reload, not a failure, so its
    // session client starts its backoff again from the first step. An older client reads it as a drop. The frame is
    // best effort: a wedged or cancelled send must not keep the socket open or hold up the reload, so every failure,
    // cancellation included, is swallowed and the socket close follows.
    private async ValueTask SafeSendReconnectAsync(IWorkloadSessionHandle handle, string reason, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReconnectFrameTimeout);
        var sent = false;
        try
        {
            sent = await handle.SendAsync(
                SessionProtocol.CreateClose(new CloseFrame($"reeve: {reason}, reconnect")),
                timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogReconnectAskFailed(_logger, ex, handle.SessionId, handle.InstanceId);
        }

        if (!sent && timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogCloseFrameNotTaken(_logger, handle.SessionId, handle.InstanceId, ReconnectFrameTimeout);
        }
    }

    public async Task OnCommandNudgeAsync(WorkloadCommandNudge nudge, CancellationToken cancellationToken)
        => await DeliverPendingForLocalSessionAsync(nudge.InstanceId, cancellationToken).ConfigureAwait(false);

    private async Task DeliverPendingForLocalSessionAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (!_localSessions.TryGetValue(instanceId, out var handle))
        {
            return;
        }

        WorkloadPresenceEntry? entry;
        try
        {
            entry = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Presence read faulted while delivering commands for instance {InstanceId}; skipping (cannot confirm ownership).", instanceId);
            return;
        }

        if (entry is null
            || !string.Equals(entry.ReplicaId, _replica.ReplicaId, StringComparison.Ordinal)
            || entry.SessionId != handle.SessionId)
        {
            return;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkloadCommandStore>();

        await store.ExpireOverdueAsync(instanceId, cancellationToken).ConfigureAwait(false);
        var pending = await store.GetPendingForInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false);
        foreach (var row in pending.Unreadable)
        {
            await FailUnreadableCommandAsync(store, row, cancellationToken).ConfigureAwait(false);
        }

        foreach (var row in pending.Deliverable)
        {
            await DeliverCommandAsync(store, handle, row, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task FailUnreadableCommandAsync(IWorkloadCommandStore store, WorkloadCommand row, CancellationToken cancellationToken)
    {
        if (await store.TryClaimForDeliveryAsync(row.Id, cancellationToken).ConfigureAwait(false)
            && await store.TryMarkDeliveryFailedAsync(
                row.Id, "The command payload could not be read.", _clock.UtcNow, cancellationToken).ConfigureAwait(false))
        {
            await SignalCommandCompletedAsync(row, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DeliverCommandAsync(
        IWorkloadCommandStore store, IWorkloadSessionHandle handle, WorkloadCommand row, CancellationToken cancellationToken)
    {
        if (!await store.TryClaimForDeliveryAsync(row.Id, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var envelope = WorkloadCommandEnvelopeFactory.ForRow(row);
        var sent = await handle.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        if (sent)
        {
            if (await store.MarkSentAsync(row.Id, handle.SessionId, cancellationToken).ConfigureAwait(false))
            {
                await SignalCommandCompletedAsync(row, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            if (await store.TryMarkDeliveryFailedAsync(
                    row.Id,
                    "Owning replica failed to deliver the command to its live session.",
                    _clock.UtcNow,
                    cancellationToken).ConfigureAwait(false))
            {
                await SignalCommandCompletedAsync(row, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task OnTerminateNudgeAsync(WorkloadSessionTerminateNudge nudge, CancellationToken cancellationToken)
        => await CloseLocalAsync(nudge.InstanceId, nudge.Reason, nudge.Superseded ? WorkloadSessionDisconnectCause.Superseded : null,
            cancellationToken).ConfigureAwait(false);

    public async Task<int> ReconcileLocalSessionsAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        var closed = 0;

        foreach (var (instanceId, handle) in _localSessions.ToArray())
        {
            WorkloadPresenceEntry? entry;
            try
            {
                entry = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Presence read faulted while reconciling local workload session for instance {InstanceId}; skipping this pass (fault is not absence).", instanceId);
                _orphanStrikes.TryRemove(instanceId, out _);
                continue;
            }

            if (entry is not null && entry.TokenExpiresAtUtc is { } expiry && now >= expiry)
            {
                _orphanStrikes.TryRemove(instanceId, out _);
                await TerminateAsync(instanceId, "token expired", cancellationToken).ConfigureAwait(false);
                closed++;
                continue;
            }

            if (entry is null && await TryWriteUnwrittenPresenceAsync(instanceId, handle.SessionId, now, cancellationToken).ConfigureAwait(false))
            {
                _orphanStrikes.TryRemove(instanceId, out _);
                continue;
            }

            var isOrphan = entry is null
                || !string.Equals(entry.ReplicaId, _replica.ReplicaId, StringComparison.Ordinal)
                || entry.SessionId != handle.SessionId;

            if (!isOrphan)
            {
                _orphanStrikes.TryRemove(instanceId, out _);
                continue;
            }

            var strikes = _orphanStrikes.AddOrUpdate(instanceId, 1, (_, s) => s + 1);
            if (strikes < OrphanStrikesToClose)
            {
                LogOrphanDeferred(_logger, instanceId, strikes, OrphanStrikesToClose);
                continue;
            }

            _orphanStrikes.TryRemove(instanceId, out _);
            await CloseLocalAsync(instanceId, "session no longer owned here (superseded/terminated on another replica)", null, cancellationToken).ConfigureAwait(false);
            closed++;
        }

        return closed;
    }

    public async ValueTask<WorkloadSessionLocality> GetLocalityAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        WorkloadPresenceEntry? entry;
        try
        {
            entry = await _presence.TryGetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogLocalityReadFaulted(_logger, ex, instanceId);
            return WorkloadSessionLocality.Unknown;
        }

        if (entry is null)
        {
            return WorkloadSessionLocality.NoSession;
        }

        return string.Equals(entry.ReplicaId, _replica.ReplicaId, StringComparison.Ordinal)
            ? WorkloadSessionLocality.Local
            : WorkloadSessionLocality.Remote;
    }

    public async Task OnFrameNudgeAsync(WorkloadFrameNudge nudge, CancellationToken cancellationToken)
    {
        if (!_localSessions.TryGetValue(nudge.InstanceId, out var handle))
        {
            return;
        }

        var parsed = SessionProtocol.Parse(nudge.FrameJson);
        if (parsed is { IsSuccess: true, Envelope: { } envelope })
        {
            await handle.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task CompleteCommandFromResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkloadCommandStore>();
        var row = await store.GetByCorrelationAsync(instanceId, response.CorrelationId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return;
        }

        row.CompleteWithResponse(response.Success, response.PayloadJson, response.ErrorMessage, _clock.UtcNow, response.ErrorCode);
        await store.UpdateAsync(row, cancellationToken).ConfigureAwait(false);

        await SignalCommandCompletedAsync(row, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask SafeCloseAsync(IWorkloadSessionHandle handle, string reason, WorkloadSessionDisconnectCause? cause,
        CancellationToken cancellationToken)
    {
        try
        {
            await handle.CloseAsync(reason, cause, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to close workload session {SessionId} for instance {InstanceId}.", handle.SessionId, handle.InstanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Superseding local workload session {OldSessionId} with {NewSessionId} for instance {InstanceId} (single-session rule).")]
    private static partial void LogSupersedingLocalSession(ILogger logger, Guid oldSessionId, Guid newSessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload instance {InstanceId} reconnected on replica {NewReplica}; nudging prior owner {OldReplica} to close session {OldSessionId} (single-session rule).")]
    private static partial void LogNudgingPriorOwner(ILogger logger, Guid instanceId, string newReplica, string oldReplica, Guid oldSessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Presence write for workload session {SessionId} of instance {InstanceId} faulted again; retrying at the next heartbeat.")]
    private static partial void LogPresenceWriteRetry(ILogger logger, Exception exception, Guid sessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Wrote the presence of workload session {SessionId} for instance {InstanceId} that its registration could not write.")]
    private static partial void LogPresenceWrittenLate(ILogger logger, Guid sessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Force-closing local workload session {SessionId} for instance {InstanceId}: {Reason}.")]
    private static partial void LogForceClosing(ILogger logger, Guid sessionId, Guid instanceId, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not ask workload session {SessionId} for instance {InstanceId} to reconnect before closing it.")]
    private static partial void LogReconnectAskFailed(ILogger logger, Exception exception, Guid sessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload session {SessionId} for instance {InstanceId} did not take its CLOSE frame within {Timeout}; closing it without one, so its sidecar backs off as after a drop.")]
    private static partial void LogCloseFrameNotTaken(ILogger logger, Guid sessionId, Guid instanceId, TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Local workload session for instance {InstanceId} looks orphaned (strike {Strike}/{Threshold}); deferring close until confirmed.")]
    private static partial void LogOrphanDeferred(ILogger logger, Guid instanceId, int strike, int threshold);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Presence read faulted resolving session locality for instance {InstanceId}; reporting Unknown.")]
    private static partial void LogLocalityReadFaulted(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Presence read faulted locating the session of instance {InstanceId}; its location is not known yet.")]
    private static partial void LogLocationReadFaulted(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A listener failed on the change of workload session {SessionId} for instance {InstanceId}.")]
    private static partial void LogSessionListenerFailed(ILogger logger, Exception exception, Guid sessionId, Guid instanceId);
}
