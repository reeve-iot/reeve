using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.Adapters.Protocol.MockGateway;

/// <summary>Behaviour knobs for the mock gateway, so a conformance test can shape the server side without
/// editing the fixture.</summary>
public sealed class MockGatewayOptions
{
    /// <summary>The heartbeat cadence advertised in HELLO_ACK (mirrors the real gateway's default of 30 s).</summary>
    public int HeartbeatSeconds { get; set; } = 30;

    /// <summary>The <b>server's own</b> protocol range advertised in the HELLO_ACK — the real gateway echoes its
    /// own pair, never the client's. Override it to exercise version negotiation.</summary>
    public ProtocolRange ServerProtocol { get; set; } =
        new(ProtocolConstants.Version, ProtocolConstants.Version);

    /// <summary>When <c>true</c> (default), the gateway sends a HELLO_ACK as soon as it accepts a well-formed
    /// HELLO. Set <c>false</c> to exercise the client's HELLO-ack timeout and reconnect path.</summary>
    public bool AutoAckHello { get; set; } = true;

    /// <summary>When <c>true</c> (default), the gateway acks inbound data-plane frames, matching the real
    /// server's at-least-once behaviour. Set <c>false</c> to test a client that must survive missing acks.</summary>
    public bool AckDataPlaneFrames { get; set; } = true;

    /// <summary>An optional gate awaited after a HELLO is accepted and before the HELLO_ACK is put on the wire,
    /// so a test can pin what the session reports while the handshake is mid-flight. <c>null</c> ⇒ no gate.</summary>
    public Func<CancellationToken, Task>? HoldHelloAck { get; set; }

    /// <summary>The expected bearer token, if the fixture should assert the header (real-socket variant only).
    /// <c>null</c> accepts any or no credential.</summary>
    public string? ExpectedBearerToken { get; set; }

    /// <summary>The route <c>{instanceId}</c> GUID this gateway represents, if the HELLO instance should be checked. <c>null</c> ⇒ skip.</summary>
    public Guid? ExpectedInstanceId { get; set; }
}
