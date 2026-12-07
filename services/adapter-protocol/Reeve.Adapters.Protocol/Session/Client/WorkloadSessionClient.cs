using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

namespace Reeve.Adapters.Protocol.Session.Client;

/// <summary>The reference WS session client for the workload gateway: connect, HELLO, full-state SNAPSHOT before
/// any incremental DATA, serve, then reconnect with backoff and full jitter. Transport and delays are injected.</summary>
public sealed class WorkloadSessionClient : IAsyncDisposable
{
    private readonly WorkloadSessionOptions options;
    private readonly IWorkloadClientTransportFactory transportFactory;
    private readonly IWorkloadSessionOwner owner;
    private readonly IWorkloadSessionObserver observer;
    private readonly ReconnectBackoff backoff;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Func<TimeSpan, CancellationToken, Task> heartbeatDelay;

    private static readonly TimeSpan MinHeartbeatInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(30);

    private readonly Channel<byte[]> outbound =
        Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1024)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

    private readonly byte[] resyncMarker = [];
    private int resyncPending;
    private AdapterHealthMessage? lastHealth;

    public WorkloadSessionClient(
        WorkloadSessionOptions options,
        IWorkloadClientTransportFactory transportFactory,
        IWorkloadSessionOwner owner,
        IWorkloadSessionObserver? observer = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<double>? backoffSample = null,
        Func<TimeSpan, CancellationToken, Task>? heartbeatDelay = null)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        this.observer = observer ?? NullWorkloadSessionObserver.Instance;
        this.delay = delay ?? Task.Delay;
        this.heartbeatDelay = heartbeatDelay ?? Task.Delay;
        backoff = new ReconnectBackoff(options.BackoffBaseDelay, options.BackoffMaxDelay, backoffSample);
    }

    /// <summary>Enqueues a DATA frame for the current or next session. Non-blocking: a full buffer drops the
    /// frame and returns <c>false</c>, and the client then sends a fresh SNAPSHOT from
    /// <see cref="IWorkloadSessionOwner.BuildSnapshotAsync"/> once the backlog has drained, followed by the last
    /// health published, so a dropped frame is repaired without a reconnect.</summary>
    public bool PublishAsync(DeviceStateMessage state, CancellationToken cancellationToken = default) =>
        Enqueue(SessionProtocol.SerializeToUtf8Bytes(SessionProtocol.CreateData(state)));

    /// <summary>Enqueues a discovered-device DATA frame. See <see cref="PublishAsync(DeviceStateMessage,CancellationToken)"/>.</summary>
    public bool PublishAsync(DiscoveredDeviceMessage discovered, CancellationToken cancellationToken = default) =>
        Enqueue(SessionProtocol.SerializeToUtf8Bytes(SessionProtocol.CreateData(discovered)));

    /// <summary>Enqueues an adapter-health DATA frame. See <see cref="PublishAsync(DeviceStateMessage,CancellationToken)"/>.</summary>
    public bool PublishAsync(AdapterHealthMessage health, CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref lastHealth, health);
        return Enqueue(SessionProtocol.SerializeToUtf8Bytes(SessionProtocol.CreateData(health)));
    }

    /// <summary>Enqueues a DATA frame of a private <paramref name="dataKind"/>, which the gateway hands to the plugin's
    /// data-frame ingestor and replicates to the replicas that observe that kind. The payload is written with
    /// <paramref name="typeInfo"/>, whose context must use the wire's camelCase and omit-null options. A frame above
    /// <see cref="SessionProtocol.MaxFrameBytes"/> is refused here, since the gateway closes a session that sends one.
    /// The frame is best-effort: no snapshot carries it, so a frame the full buffer drops (the call returns
    /// <c>false</c>) or one discarded with the buffer at the next connect is not re-sent. A kind that carries current
    /// state is re-published from <see cref="IWorkloadSessionObserver.OnSnapshotSent"/>, which runs after the snapshot
    /// of every connect and of every repair.</summary>
    /// <exception cref="ArgumentException"><paramref name="dataKind"/> is blank or names a well-known kind
    /// (<c>state</c>, <c>discovered</c>, <c>health</c>) or <c>snapshot</c>; the well-known kinds have their own overloads.
    /// Or the serialized frame is larger than <see cref="SessionProtocol.MaxFrameBytes"/>.</exception>
    public bool PublishAsync<T>(T payload, string dataKind, JsonTypeInfo<T> typeInfo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataKind);
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (SessionDataKinds.IsWellKnown(dataKind) || dataKind == SnapshotObservationKind)
        {
            throw new ArgumentException($"The data kind '{dataKind}' is reserved; publish it through its own overload.", nameof(dataKind));
        }

        var frame = SessionProtocol.SerializeToUtf8Bytes(SessionProtocol.CreateData(payload, dataKind, typeInfo));
        if (frame.Length > SessionProtocol.MaxFrameBytes)
        {
            throw new ArgumentException(
                $"The '{dataKind}' frame is {frame.Length} bytes, above the gateway's {SessionProtocol.MaxFrameBytes}-byte frame limit.", nameof(payload));
        }

        return Enqueue(frame);
    }

    private const string SnapshotObservationKind = "snapshot";

    private bool Enqueue(byte[] frame)
    {
        if (outbound.Writer.TryWrite(frame))
        {
            return true;
        }

        Volatile.Write(ref resyncPending, 1);
        outbound.Writer.TryWrite(resyncMarker);
        return false;
    }

    private void DrainOutbound()
    {
        while (outbound.Reader.TryRead(out _))
        {
        }
    }

    /// <summary>Runs the connect-handshake-snapshot-serve loop, reconnecting with backoff and jitter. Returns
    /// only on cancellation.</summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var healthy = false;
            try
            {
                healthy = await RunOneSessionAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                observer.OnSessionFaulted(ex);
            }

            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            if (healthy)
            {
                backoff.Reset();
            }

            var wait = backoff.NextDelay();
            observer.OnReconnectScheduled(backoff.Attempt, wait);
            try
            {
                await delay(wait, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task<bool> RunOneSessionAsync(CancellationToken stoppingToken)
    {
        var transport = transportFactory.Create();
        await using var transportDisposal = transport.ConfigureAwait(false);

        try
        {
            await transport.ConnectAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            observer.OnConnectFailed(ex);
            return false;
        }

        var hello = new HelloFrame(
            options.InstanceId,
            options.AppVersion,
            options.SpecHash,
            options.Protocol,
            options.ApiSchema);
        await transport.SendAsync(SessionProtocol.SerializeToUtf8Bytes(SessionProtocol.CreateHello(hello)), stoppingToken).ConfigureAwait(false);

        var handshake = await AwaitHelloAckAsync(transport, stoppingToken).ConfigureAwait(false);
        if (handshake is not { } established)
        {
            await transport.CloseAsync(WebSocketCloseStatus.ProtocolError, "no hello-ack", stoppingToken).ConfigureAwait(false);
            return false;
        }

        observer.OnSessionEstablished();

        var heartbeatInterval = NegotiateHeartbeatInterval(established.Ack.HeartbeatSeconds);

        DrainOutbound();
        Volatile.Write(ref resyncPending, 0);

        var snapshot = await owner.BuildSnapshotAsync(stoppingToken).ConfigureAwait(false);
        foreach (var frame in SessionProtocol.CreateSnapshotFrames(snapshot))
        {
            await transport.SendAsync(SessionProtocol.SerializeToUtf8Bytes(frame), stoppingToken).ConfigureAwait(false);
        }

        observer.OnSnapshotSent(snapshot);

        if (Volatile.Read(ref lastHealth) is { } health)
        {
            await transport.SendAsync(SessionProtocol.SerializeToUtf8Bytes(SessionProtocol.CreateData(health)), stoppingToken).ConfigureAwait(false);
        }

        var servingSince = options.Time.GetTimestamp();
        var deduplicator = new MessageDeduplicator(options.DeduplicatorCapacity);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var sendLock = new SemaphoreSlim(1, 1);
        var send = PumpOutboundAsync(transport, sendLock, sessionCts.Token);
        var receive = ReceiveLoopAsync(transport, sendLock, deduplicator, established.PreHandshakeFrames, sessionCts.Token);
        var heartbeat = SelfHeartbeatLoopAsync(transport, sendLock, heartbeatInterval, sessionCts.Token);

        try
        {
            await Task.WhenAny(send, receive, heartbeat).ConfigureAwait(false);
        }
        finally
        {
            await sessionCts.CancelAsync().ConfigureAwait(false);
            await transport.CloseAsync(WebSocketCloseStatus.NormalClosure, "session ending", CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(Swallow(send), Swallow(receive), Swallow(heartbeat)).ConfigureAwait(false);
        }

        // A CLOSE frame after the handshake is the gateway asking for a reconnect (a plugin instance start wants a
        // fresh snapshot), not a failure, so it does not climb the backoff. A drop, a reauth or a rejection still does
        // until a session has served for the backoff cap.
        var closedByGateway = receive.IsCompletedSuccessfully && receive.Result;
        return closedByGateway || options.Time.GetElapsedTime(servingSince) >= options.BackoffMaxDelay;
    }

    private readonly record struct HandshakeOutcome(HelloAckFrame Ack, IReadOnlyList<SessionEnvelope> PreHandshakeFrames);

    private const int MaxPreHandshakeFrames = 64;

    private async Task<HandshakeOutcome?> AwaitHelloAckAsync(IWorkloadClientTransport transport, CancellationToken stoppingToken)
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadlineCts.CancelAfter(options.HelloAckTimeout);
        var token = deadlineCts.Token;
        var buffered = new List<SessionEnvelope>();

        try
        {
            while (!token.IsCancellationRequested)
            {
                var raw = await transport.ReceiveAsync(token).ConfigureAwait(false);
                if (raw is null)
                {
                    return null;
                }

                var parsed = SessionProtocol.Parse(raw);
                if (!parsed.IsSuccess || parsed.Envelope is not { } envelope)
                {
                    continue;
                }

                switch (envelope.Type)
                {
                    case SessionFrameType.HelloAck:
                        var ack = SessionProtocol.TryReadPayload<HelloAckFrame>(envelope).Payload
                                  ?? new HelloAckFrame(options.Protocol, (int)DefaultHeartbeatInterval.TotalSeconds);
                        return new HandshakeOutcome(ack, buffered);
                    case SessionFrameType.Error:
                    case SessionFrameType.Close:
                        return null;
                    case SessionFrameType.Heartbeat:
                        continue;
                    default:
                        if (buffered.Count >= MaxPreHandshakeFrames)
                        {
                            observer.OnPreHandshakeFrameDropped(envelope.Type, envelope.MessageId);
                            continue;
                        }

                        buffered.Add(envelope);
                        continue;
                }
            }
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
        }

        return null;
    }

    private static TimeSpan NegotiateHeartbeatInterval(int heartbeatSeconds)
    {
        if (heartbeatSeconds <= 0)
            return DefaultHeartbeatInterval;

        var interval = TimeSpan.FromSeconds(heartbeatSeconds);
        return interval < MinHeartbeatInterval ? MinHeartbeatInterval : interval;
    }

    private async Task SelfHeartbeatLoopAsync(IWorkloadClientTransport transport, SemaphoreSlim sendLock, TimeSpan interval, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await heartbeatDelay(interval, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                await SendControlAsync(transport, sendLock, SessionProtocol.CreateHeartbeat(), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private async Task PumpOutboundAsync(IWorkloadClientTransport transport, SemaphoreSlim sendLock, CancellationToken token)
    {
        try
        {
            while (await outbound.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (outbound.Reader.TryRead(out var frame))
                {
                    if (!ReferenceEquals(frame, resyncMarker))
                    {
                        await SendBytesAsync(transport, sendLock, frame, token).ConfigureAwait(false);
                    }
                }

                if (Interlocked.Exchange(ref resyncPending, 0) == 1)
                {
                    await ResyncAsync(transport, sendLock, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private async Task ResyncAsync(IWorkloadClientTransport transport, SemaphoreSlim sendLock, CancellationToken token)
    {
        var snapshot = await owner.BuildSnapshotAsync(token).ConfigureAwait(false);
        foreach (var frame in SessionProtocol.CreateSnapshotFrames(snapshot))
        {
            await SendSerializedAsync(transport, sendLock, frame, token).ConfigureAwait(false);
        }

        observer.OnSnapshotSent(snapshot);

        if (Volatile.Read(ref lastHealth) is { } health)
        {
            await SendSerializedAsync(transport, sendLock, SessionProtocol.CreateData(health), token).ConfigureAwait(false);
        }
    }

    /// <summary>Returns true when the session ended on a CLOSE frame from the gateway.</summary>
    private async Task<bool> ReceiveLoopAsync(
        IWorkloadClientTransport transport,
        SemaphoreSlim sendLock,
        MessageDeduplicator deduplicator,
        IReadOnlyList<SessionEnvelope> preHandshakeFrames,
        CancellationToken token)
    {
        using var commands = new InboundCommandScope(Math.Max(1, options.MaxConcurrentCommands));
        try
        {
            foreach (var buffered in preHandshakeFrames)
            {
                if (token.IsCancellationRequested)
                {
                    return false;
                }

                await DispatchAsync(transport, sendLock, deduplicator, commands, buffered, token).ConfigureAwait(false);
            }

            while (!token.IsCancellationRequested)
            {
                var raw = await transport.ReceiveAsync(token).ConfigureAwait(false);
                if (raw is null)
                {
                    return false;
                }

                var parsed = SessionProtocol.Parse(raw);
                if (!parsed.IsSuccess || parsed.Envelope is not { } envelope)
                {
                    continue;
                }

                await DispatchAsync(transport, sendLock, deduplicator, commands, envelope, token).ConfigureAwait(false);
            }
        }
        catch (SessionClosedByPeerException)
        {
            return true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            await commands.DrainAsync().ConfigureAwait(false);
        }

        return false;
    }

    private async Task DispatchAsync(
        IWorkloadClientTransport transport,
        SemaphoreSlim sendLock,
        MessageDeduplicator deduplicator,
        InboundCommandScope commands,
        SessionEnvelope envelope,
        CancellationToken token)
    {
        switch (envelope.Type)
        {
            case SessionFrameType.Heartbeat:
                await SendControlAsync(transport, sendLock, SessionProtocol.CreateHeartbeat(), token).ConfigureAwait(false);
                return;

            case SessionFrameType.Ack:
                return;

            case SessionFrameType.HelloAck:
                return;

            case SessionFrameType.Reauth:
                observer.OnReauthRequested(SessionProtocol.TryReadPayload<ReauthFrame>(envelope).Payload?.Reason);
                throw new ReauthReconnectException();

            case SessionFrameType.Close:
                observer.OnServerClose(SessionProtocol.TryReadPayload<CloseFrame>(envelope).Payload?.Reason);
                throw new SessionClosedByPeerException();

            case SessionFrameType.Command:
                await HandleCommandAsync(transport, sendLock, deduplicator, commands, envelope, token).ConfigureAwait(false);
                return;

            default:
                await SendControlAsync(transport, sendLock, SessionProtocol.CreateAck(envelope.MessageId), token).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleCommandAsync(
        IWorkloadClientTransport transport,
        SemaphoreSlim sendLock,
        MessageDeduplicator deduplicator,
        InboundCommandScope commands,
        SessionEnvelope envelope,
        CancellationToken token)
    {
        await SendControlAsync(transport, sendLock, SessionProtocol.CreateAck(envelope.MessageId), token).ConfigureAwait(false);
        if (!deduplicator.TrySee(envelope.MessageId))
        {
            return;
        }

        var read = SessionProtocol.TryReadPayload<AdapterCommand>(envelope);
        if (read is not { IsSuccess: true, Payload: { } command })
        {
            return;
        }

        commands.Start(ct => ExecuteCommandAsync(transport, sendLock, command, ct), token);
    }

    private async Task ExecuteCommandAsync(
        IWorkloadClientTransport transport,
        SemaphoreSlim sendLock,
        AdapterCommand command,
        CancellationToken token)
    {
        AdapterCommandResponse response;
        try
        {
            response = await owner.HandleCommandAsync(command, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            response = new AdapterCommandResponse(command.CorrelationId, false, ErrorCode: "handler_error", ErrorMessage: ex.Message);
        }

        try
        {
            await SendControlAsync(transport, sendLock, SessionProtocol.CreateCommandResponse(response), token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private sealed class InboundCommandScope(int maxConcurrency) : IDisposable
    {
        private readonly SemaphoreSlim gate = new(maxConcurrency, maxConcurrency);
        private readonly ConcurrentDictionary<Task, byte> inFlight = new();

        public void Start(Func<CancellationToken, Task> work, CancellationToken token)
        {
            Task? task = null;
            task = Task.Run(async () =>
            {
                try
                {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    await work(token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
                finally
                {
                    gate.Release();
                    if (task is not null)
                    {
                        inFlight.TryRemove(task, out _);
                    }
                }
            }, CancellationToken.None);

            inFlight.TryAdd(task, 0);
            if (task.IsCompleted)
            {
                inFlight.TryRemove(task, out _);
            }
        }

        public async Task DrainAsync()
        {
            try
            {
                await Task.WhenAll(inFlight.Keys.ToArray()).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        public void Dispose() => gate.Dispose();
    }

    private static async Task SendControlAsync(IWorkloadClientTransport transport, SemaphoreSlim sendLock, SessionEnvelope envelope, CancellationToken token) =>
        await SendSerializedAsync(transport, sendLock, envelope, token).ConfigureAwait(false);

    private static Task SendSerializedAsync(IWorkloadClientTransport transport, SemaphoreSlim sendLock, SessionEnvelope envelope, CancellationToken token) =>
        SendBytesAsync(transport, sendLock, SessionProtocol.SerializeToUtf8Bytes(envelope), token);

    private static async Task SendBytesAsync(IWorkloadClientTransport transport, SemaphoreSlim sendLock, byte[] frame, CancellationToken token)
    {
        await sendLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await transport.SendAsync(frame, token).ConfigureAwait(false);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task Swallow(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        outbound.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    private sealed class SessionClosedByPeerException : Exception;

    private sealed class ReauthReconnectException : Exception;
}
