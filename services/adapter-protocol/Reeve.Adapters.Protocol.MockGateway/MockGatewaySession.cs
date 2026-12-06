using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.Adapters.Protocol.MockGateway;

/// <summary>Server-side protocol logic for one accepted connection, mirroring the real gateway. Runs over an
/// <see cref="IServerChannel"/> so the same logic serves a Kestrel socket and the in-memory pair.</summary>
public sealed class MockGatewaySession
{
    private readonly IServerChannel channel;
    private readonly MockGatewayOptions options;
    private readonly GatewayFrameRecorder recorder;
    private readonly int sessionOrdinal;
    private readonly Func<DateTimeOffset> clock;
    private readonly MessageDeduplicator deduplicator = new();

    private volatile bool helloAccepted;

    internal MockGatewaySession(
        IServerChannel channel,
        MockGatewayOptions options,
        GatewayFrameRecorder recorder,
        int sessionOrdinal,
        Func<DateTimeOffset> clock)
    {
        this.channel = channel;
        this.options = options;
        this.recorder = recorder;
        this.sessionOrdinal = sessionOrdinal;
        this.clock = clock;
    }

    /// <summary>The HELLO this connection presented and the gateway accepted, once the handshake completes.</summary>
    public HelloFrame? AcceptedHello { get; private set; }

    /// <summary>The HELLO_ACK this session sent back, or <c>null</c> if it has not acked. Carries the SERVER's protocol range, not the client's echo.</summary>
    public HelloAckFrame? SentHelloAck { get; private set; }

    /// <summary>Whether the handshake completed (a valid HELLO was received and, if configured, acked).</summary>
    public bool IsEstablished => helloAccepted;

    /// <summary>Sends a server→client heartbeat (the real gateway pings every 20–30 s). Used to test the client's heartbeat handling.</summary>
    public Task SendHeartbeatAsync(CancellationToken cancellationToken) =>
        SendAsync(SessionProtocol.CreateHeartbeat(), cancellationToken);

    /// <summary>Sends a COMMAND to the client (to exercise COMMAND → COMMAND_RESPONSE). Returns the sent messageId.</summary>
    public async Task<string> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken)
    {
        var envelope = SessionProtocol.CreateCommand(command);
        await SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        return envelope.MessageId;
    }

    /// <summary>Re-sends an already-built envelope verbatim (same messageId) — used to test the client's inbound de-dup.</summary>
    public Task SendRawAsync(SessionEnvelope envelope, CancellationToken cancellationToken) => SendAsync(envelope, cancellationToken);

    /// <summary>Sends a <c>reauth</c> frame to exercise the client's re-present path.</summary>
    public Task SendReauthAsync(string? reason, CancellationToken cancellationToken) =>
        SendAsync(SessionProtocol.CreateReauth(new ReauthFrame(reason)), cancellationToken);

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!await HandshakeAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await ServeAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HandshakeAsync(CancellationToken cancellationToken)
    {
        var raw = await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false);
        if (raw is null)
        {
            return false;
        }

        var parsed = SessionProtocol.Parse(raw);
        if (!parsed.IsSuccess || parsed.Envelope is not { Type: SessionFrameType.Hello } envelope)
        {
            await SendAsync(SessionProtocol.CreateError(new ErrorFrame("expected_hello", "First frame must be HELLO.")), cancellationToken).ConfigureAwait(false);
            return false;
        }

        var hello = SessionProtocol.TryReadPayload<HelloFrame>(envelope).Payload;
        var conformance = HelloConformance.Verify(hello, options.ExpectedInstanceId);
        if (!conformance.IsValid)
        {
            await SendAsync(SessionProtocol.CreateError(new ErrorFrame("bad_hello", conformance.Error.ToString())), cancellationToken).ConfigureAwait(false);
            return false;
        }

        AcceptedHello = hello;
        recorder.RecordConnectionHello(hello!);

        if (options.AutoAckHello)
        {
            if (options.HoldHelloAck is not null)
            {
                await options.HoldHelloAck(cancellationToken).ConfigureAwait(false);
            }

            var ack = new HelloAckFrame(options.ServerProtocol, options.HeartbeatSeconds, Guid.NewGuid().ToString());
            SentHelloAck = ack;
            recorder.RecordHelloAck(ack);
            await SendAsync(SessionProtocol.CreateHelloAck(ack), cancellationToken).ConfigureAwait(false);
        }

        helloAccepted = true;
        return true;
    }

    private async Task ServeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            byte[]? raw;
            try
            {
                raw = await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (raw is null)
            {
                return;
            }

            var parsed = SessionProtocol.Parse(raw);
            if (!parsed.IsSuccess || parsed.Envelope is not { } envelope)
            {
                continue;
            }

            recorder.RecordFrame(new RecordedFrame(envelope, clock(), sessionOrdinal));
            await OnFrameAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task OnFrameAsync(SessionEnvelope envelope, CancellationToken cancellationToken)
    {
        switch (envelope.Type)
        {
            case SessionFrameType.Heartbeat:
            case SessionFrameType.Ack:
                return;

            case SessionFrameType.Hello:
                recorder.RecordProtocolViolation(envelope);
                await SendAsync(
                    SessionProtocol.CreateError(new ErrorFrame("unexpected_hello", "HELLO is only valid as the first frame of a connection; reauthenticate by reconnecting.")),
                    cancellationToken).ConfigureAwait(false);
                return;

            case SessionFrameType.Snapshot:
            case SessionFrameType.Data:
            case SessionFrameType.CommandResponse:
                if (options.AckDataPlaneFrames)
                {
                    await SendAsync(SessionProtocol.CreateAck(envelope.MessageId), cancellationToken).ConfigureAwait(false);
                }

                deduplicator.TrySee(envelope.MessageId);
                return;

            default:
                return;
        }
    }

    private async Task SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken)
    {
        try
        {
            await channel.SendAsync(SessionProtocol.SerializeToUtf8Bytes(envelope), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }
}
