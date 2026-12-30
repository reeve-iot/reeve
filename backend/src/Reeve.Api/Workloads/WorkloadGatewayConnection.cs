using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Api.Http;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginObservation;

namespace Reeve.Api.Workloads;

internal sealed partial class WorkloadGatewayConnection : IWorkloadSessionHandle, IAsyncDisposable
{
    private const int MaxInboundMessageBytes = 1024 * 1024;

    private readonly WebSocket socket;
    private readonly IWorkloadSessionSink sink;
    private readonly AdapterSessionStates states;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly MessageDeduplicator deduplicator = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly CancellationTokenSource closeCts = new();
    private readonly CancellationToken closingToken;
    private readonly ConcurrentDictionary<string, int> dropCounts = new(StringComparer.Ordinal);

    private int closed;
    private int serverCloseCause = -1;
    private int dispatching;
    private long lastActivityUtcTicks;

    public WorkloadGatewayConnection(
        WebSocket socket,
        Guid instanceId,
        Guid sessionId,
        HelloFrame hello,
        DateTimeOffset connectedAtUtc,
        DateTimeOffset? tokenExpiresAtUtc,
        IWorkloadSessionSink sink,
        TimeProvider time,
        ILogger logger)
    {
        this.socket = socket;
        this.sink = sink;
        this.time = time;
        this.logger = logger;
        states = new AdapterSessionStates(instanceId);
        InstanceId = instanceId;
        SessionId = sessionId;
        HeartbeatSeconds = HeartbeatPolicy.DefaultHeartbeatSeconds;
        closingToken = closeCts.Token;
        LastActivityUtc = connectedAtUtc;
        Info = new WorkloadSessionInfo(
            instanceId,
            sessionId,
            hello.SpecHash,
            hello.Protocol,
            hello.AppVersion,
            hello.ApiSchema,
            connectedAtUtc,
            connectedAtUtc,
            tokenExpiresAtUtc);
    }

    public Guid InstanceId { get; }

    public Guid SessionId { get; }

    public WorkloadSessionInfo Info
    {
        get => field with { LastActivityUtc = IsDispatching ? time.GetUtcNow() : LastActivityUtc };
    }

    public int HeartbeatSeconds { get; }

    public DateTimeOffset LastActivityUtc
    {
        get => new(Volatile.Read(ref lastActivityUtcTicks), TimeSpan.Zero);
        private set => Volatile.Write(ref lastActivityUtcTicks, value.UtcTicks);
    }

    public bool IsDispatching => Volatile.Read(ref dispatching) != 0;

    public CancellationToken ClosingToken => closingToken;

    public bool IsClosed => Volatile.Read(ref closed) != 0;

    public WorkloadSessionDisconnectCause? ServerCloseCause =>
        Volatile.Read(ref serverCloseCause) is var cause and >= 0 ? (WorkloadSessionDisconnectCause)cause : null;

    public bool IsTokenExpired(DateTimeOffset nowUtc) =>
        Info.TokenExpiresAtUtc is { } expiry && nowUtc >= expiry;

    public bool IsTokenNearExpiry(DateTimeOffset nowUtc, TimeSpan window) =>
        Info.TokenExpiresAtUtc is { } expiry && expiry - nowUtc <= window;

    internal void MarkActivityForTest(DateTimeOffset activityUtc) => LastActivityUtc = activityUtc;

    public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default) =>
        SendAsync(SessionProtocol.CreateCommand(command), cancellationToken);

    public async ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref closed) != 0 || socket.State != WebSocketState.Open)
        {
            return false;
        }

        var bytes = SessionProtocol.SerializeToUtf8Bytes(envelope);
        await sendLock.WaitAsync(cancellationToken);
        try
        {
            if (socket.State != WebSocketState.Open)
            {
                return false;
            }

            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            sendLock.Release();
        }
    }

    public Task CloseOutputGoingAwayAsync(string reason, CancellationToken cancellationToken) =>
        ShutdownAwareRequest.CloseOutputGoingAwayAsync(socket, sendLock, reason, cancellationToken);

    public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default) =>
        CloseAsync(reason, null, cancellationToken);

    public async ValueTask CloseAsync(string reason, WorkloadSessionDisconnectCause? cause, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref closed, 1, 0) != 0)
        {
            return;
        }

        if (cause is { } recorded)
        {
            Volatile.Write(ref serverCloseCause, (int)recorded);
        }

        try
        {
            await closeCts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
        }

        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                var status = reason.Length > 120 ? reason[..120] : reason;
                await sendLock.WaitAsync(cancellationToken);
                try
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, status, cancellationToken);
                }
                finally
                {
                    sendLock.Release();
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    public async Task<WorkloadSessionDisconnectCause?> ReceiveLoopAsync(Func<DateTimeOffset> clock, CancellationToken hostToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(hostToken, closeCts.Token);
        var token = linked.Token;
        var buffer = new byte[8192];

        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            using var message = new MemoryStream();
            var (received, cause) = await ReceiveMessageAsync(message, buffer, token);
            if (!received)
            {
                return cause;
            }

            LastActivityUtc = clock();

            var frame = message.ToArray();
            var parsed = SessionProtocol.Parse(frame);
            var envelope = parsed is { IsSuccess: true, Envelope: { } e } ? e : null;

            if (envelope is null)
            {
                LogUnparseableFrame(logger, SessionId, parsed.Error);
                continue;
            }

            Volatile.Write(ref dispatching, 1);
            try
            {
                await DispatchAsync(envelope, token);
            }
            finally
            {
                LastActivityUtc = clock();
                Volatile.Write(ref dispatching, 0);
            }
        }

        return null;
    }

    private async Task<(bool Received, WorkloadSessionDisconnectCause? Cause)> ReceiveMessageAsync(MemoryStream message, byte[] buffer, CancellationToken token)
    {
        WebSocketReceiveResult result;
        try
        {
            do
            {
                result = await socket.ReceiveAsync(buffer, token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return (false, null);
                }

                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxInboundMessageBytes)
                {
                    logger.LogWarning("Workload session {SessionId} sent an oversized frame; closing.", SessionId);
                    return (false, WorkloadSessionDisconnectCause.ProtocolError);
                }
            }
            while (!result.EndOfMessage);
        }
        catch (OperationCanceledException)
        {
            return (false, null);
        }
        catch (WebSocketException)
        {
            return (false, WorkloadSessionDisconnectCause.TransportError);
        }

        return (true, null);
    }

    private async Task DispatchAsync(SessionEnvelope envelope, CancellationToken token)
    {
        switch (envelope.Type)
        {
            case SessionFrameType.Heartbeat:
                return;

            case SessionFrameType.Ack:
                return;

            case SessionFrameType.Close:
                await CloseAsync("peer requested close", token);
                return;

            case SessionFrameType.Hello:
                LogMidSessionHello(logger, SessionId);
                await SendAsync(
                    SessionProtocol.CreateError(new ErrorFrame("unexpected_hello", "HELLO is only valid as the first frame of a connection; reauthenticate by reconnecting.")),
                    token);
                return;
        }

        await SendAsync(SessionProtocol.CreateAck(envelope.MessageId), token);
        if (!deduplicator.TrySee(envelope.MessageId))
        {
            return;
        }

        await DispatchToSinkAsync(envelope, token);
    }

    private async Task DispatchToSinkAsync(SessionEnvelope envelope, CancellationToken token)
    {
        var dispatch = DispatchFrameAsync(envelope, token);
        using (var stall = new CancellationTokenSource(HeartbeatPolicy.StalledDispatchTimeout(HeartbeatSeconds), time))
        {
            try
            {
                await dispatch.WaitAsync(stall.Token);
            }
            catch (OperationCanceledException) when (stall.IsCancellationRequested && !dispatch.IsCompleted)
            {
                _ = SettleAbandonedAsync(dispatch, envelope, token);
                if (!token.IsCancellationRequested)
                {
                    logger.LogWarning(
                        "Workload session {SessionId} of instance {InstanceId} closes: the server's dispatch of a {Type} frame did not return within {Bound}.",
                        SessionId, InstanceId, envelope.Type, HeartbeatPolicy.StalledDispatchTimeout(HeartbeatSeconds));
                    await CloseAsync("dispatch stalled", WorkloadSessionDisconnectCause.DispatchStalled, CancellationToken.None);
                }

                return;
            }
            catch (Exception) when (dispatch.IsCompleted)
            {
            }
        }

        await SettleAsync(dispatch, envelope, token);
    }

    private async Task SettleAsync(Task dispatch, SessionEnvelope envelope, CancellationToken token)
    {
        try
        {
            await dispatch;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            if (envelope.Type == SessionFrameType.Snapshot && !IsClosed && !token.IsCancellationRequested)
            {
                LogSnapshotNotHandled(logger, ex, SessionId, InstanceId);
                await CloseAsync("snapshot not handled", WorkloadSessionDisconnectCause.SnapshotNotHandled, CancellationToken.None);
                return;
            }

            NoteSinkDrop(envelope, ex);
        }
    }

    private async Task SettleAbandonedAsync(Task dispatch, SessionEnvelope envelope, CancellationToken token)
    {
        try
        {
            await SettleAsync(dispatch, envelope, token);
        }
        catch (Exception ex)
        {
            LogStalledDispatchEnded(logger, ex, SessionId, envelope.Type);
        }
    }

    private void NoteSinkDrop(SessionEnvelope envelope, Exception ex)
    {
        var (level, count) = NoteDrop("sink:" + envelope.Type);
        LogSinkThrew(logger, level, ex, SessionId, envelope.Type, count);
    }

    private async Task DispatchFrameAsync(SessionEnvelope envelope, CancellationToken token)
    {
        switch (AdapterFrameRouting.Of(envelope.Type, envelope.DataKind))
        {
            case AdapterFrameRoute.Snapshot:
                await HandleSnapshotAsync(envelope, token);
                break;
            case AdapterFrameRoute.State:
            case AdapterFrameRoute.Discovered:
            case AdapterFrameRoute.Health:
                await RouteByDataKindAsync(envelope, envelope.DataKind!, token);
                break;
            case AdapterFrameRoute.PrivateData:
                await sink.OnDataAsync(InstanceId, envelope, token);
                break;
            case AdapterFrameRoute.ShapeHeuristic:
                await RouteByShapeHeuristicAsync(envelope, token);
                break;
            case AdapterFrameRoute.CommandResponse:
                if (SessionProtocol.TryReadPayload<AdapterCommandResponse>(envelope) is { IsSuccess: true, Payload: { } response })
                {
                    await sink.OnCommandResponseAsync(InstanceId, response, token);
                }
                break;
            default:
                LogUnhandledFrameType(logger, SessionId, envelope.Type);
                break;
        }
    }

    private async Task HandleSnapshotAsync(SessionEnvelope envelope, CancellationToken token)
    {
        var read = SessionProtocol.TryReadPayload<SnapshotPayload>(envelope);
        if (read is { IsSuccess: true, Payload: { } snapshot })
        {
            await sink.OnSnapshotAsync(
                states,
                new SnapshotPayloadEnvelope(snapshot.Devices ?? [], snapshot.States ?? []),
                token);
            return;
        }

        LogSnapshotUnreadable(logger, SessionId, InstanceId);
    }

    private async Task RouteByDataKindAsync(SessionEnvelope envelope, string dataKind, CancellationToken token)
    {
        switch (dataKind)
        {
            case SessionDataKinds.State when SessionProtocol.TryReadPayload<DeviceStateMessage>(envelope) is { IsSuccess: true, Payload: { ExternalId.Length: > 0 } state }:
                await sink.OnDeviceStateAsync(states, state, token);
                return;
            case SessionDataKinds.Discovered when SessionProtocol.TryReadPayload<DiscoveredDeviceMessage>(envelope) is { IsSuccess: true, Payload: { ExternalId.Length: > 0 } discovered }:
                await sink.OnDiscoveredDeviceAsync(InstanceId, discovered, token);
                return;
            case SessionDataKinds.Health when SessionProtocol.TryReadPayload<AdapterHealthMessage>(envelope) is { IsSuccess: true, Payload: { } health }:
                await sink.OnHealthAsync(InstanceId, health, token);
                return;
            default:
                var (level, count) = NoteDrop("tagged:" + dataKind);
                if (logger.IsEnabled(level))
                {
                    var payloadBytes = PayloadByteLength(envelope);
                    LogTaggedPayloadUnparsed(logger, level, SessionId, dataKind, payloadBytes, count);
                }

                return;
        }
    }

    private async Task RouteByShapeHeuristicAsync(SessionEnvelope envelope, CancellationToken token)
    {
        if (SessionProtocol.TryReadPayload<DeviceStateMessage>(envelope) is { IsSuccess: true, Payload: { } state } && LooksLikeState(state))
        {
            await sink.OnDeviceStateAsync(states, state, token);
            return;
        }

        if (SessionProtocol.TryReadPayload<DiscoveredDeviceMessage>(envelope) is { IsSuccess: true, Payload: { } discovered } && LooksLikeDiscovered(discovered))
        {
            await sink.OnDiscoveredDeviceAsync(InstanceId, discovered, token);
            return;
        }

        if (SessionProtocol.TryReadPayload<AdapterHealthMessage>(envelope) is { IsSuccess: true, Payload: { } health })
        {
            await sink.OnHealthAsync(InstanceId, health, token);
            return;
        }

        var (level, count) = NoteDrop("untagged");
        if (logger.IsEnabled(level))
        {
            var payloadBytes = PayloadByteLength(envelope);
            LogUntaggedPayloadUnmatched(logger, level, SessionId, payloadBytes, count);
        }
    }

    private (LogLevel Level, int Count) NoteDrop(string reason)
    {
        var count = dropCounts.AddOrUpdate(reason, 1, (_, seen) => seen + 1);
        return (count == 1 ? LogLevel.Warning : LogLevel.Debug, count);
    }

    private static int PayloadByteLength(SessionEnvelope envelope) =>
        envelope.Payload is { } payload ? payload.GetRawText().Length : 0;

    private static bool LooksLikeState(DeviceStateMessage state) =>
        !string.IsNullOrEmpty(state.ExternalId) && state.Telemetry is { Count: > 0 };

    private static bool LooksLikeDiscovered(DiscoveredDeviceMessage discovered) =>
        !string.IsNullOrEmpty(discovered.ExternalId) && !string.IsNullOrEmpty(discovered.Vendor);

    public async ValueTask DisposeAsync()
    {
        await CloseAsync("session disposed", CancellationToken.None);
        sendLock.Dispose();
        closeCts.Dispose();
        socket.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload session {SessionId} sent an unparseable frame ({Error}); dropping.")]
    private static partial void LogUnparseableFrame(ILogger logger, Guid sessionId, SessionParseError error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload session {SessionId} sent a mid-session HELLO; replying unexpected_hello and keeping the session open.")]
    private static partial void LogMidSessionHello(ILogger logger, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload session {SessionId}: a {Type} frame dispatch abandoned as stalled ended.")]
    private static partial void LogStalledDispatchEnded(ILogger logger, Exception exception, Guid sessionId, SessionFrameType type);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workload session {SessionId} of instance {InstanceId} closes: its snapshot could not be handled, and without it the plugin does not know the devices. The adapter sends it again when it reconnects.")]
    private static partial void LogSnapshotNotHandled(ILogger logger, Exception exception, Guid sessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workload session {SessionId} of instance {InstanceId} sent a snapshot that cannot be read; it is dropped, and so are the device states of the session until it sends one that can be read. Check that the adapter's version fits the plugin.")]
    private static partial void LogSnapshotUnreadable(ILogger logger, Guid sessionId, Guid instanceId);

    [LoggerMessage(Message = "Workload session {SessionId} sink threw handling a {Type} frame; dropping the frame and keeping the session (drop {DropCount} of this kind on this session; only the first is a Warning).")]
    private static partial void LogSinkThrew(ILogger logger, LogLevel level, Exception exception, Guid sessionId, SessionFrameType type, int dropCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload session {SessionId} sent an unhandled frame type {Type}; dropping.")]
    private static partial void LogUnhandledFrameType(ILogger logger, Guid sessionId, SessionFrameType type);

    [LoggerMessage(Message = "Workload session {SessionId} sent a Data frame tagged {DataKind} whose payload did not parse to that model ({PayloadBytes} bytes); dropping (drop {DropCount} of this kind on this session; only the first is a Warning).")]
    private static partial void LogTaggedPayloadUnparsed(ILogger logger, LogLevel level, Guid sessionId, string dataKind, int payloadBytes, int dropCount);

    [LoggerMessage(Message = "Workload session {SessionId} sent an un-discriminated Data frame that matched no payload model ({PayloadBytes} bytes); dropping (drop {DropCount} of this kind on this session; only the first is a Warning).")]
    private static partial void LogUntaggedPayloadUnmatched(ILogger logger, LogLevel level, Guid sessionId, int payloadBytes, int dropCount);
}
