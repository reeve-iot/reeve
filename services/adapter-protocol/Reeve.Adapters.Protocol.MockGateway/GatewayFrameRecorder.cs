using System.Collections.Concurrent;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.Adapters.Protocol.MockGateway;

/// <summary>Thread-safe record of everything the mock gateway received, exposing the conformance queries a
/// session-client test needs. Shared by both server variants so assertions read the same on either.</summary>
public sealed class GatewayFrameRecorder
{
    private readonly ConcurrentQueue<RecordedFrame> frames = new();
    private readonly ConcurrentQueue<HelloFrame> hellos = new();
    private readonly ConcurrentQueue<HelloAckFrame> helloAcks = new();
    private readonly ConcurrentQueue<SessionEnvelope> protocolViolations = new();
    private int connectionCount;

    /// <summary>Every inbound frame, in arrival order across all connections.</summary>
    public IReadOnlyList<RecordedFrame> Frames => frames.ToArray();

    /// <summary>Every accepted HELLO, one per fresh-socket handshake. A mid-session HELLO is a protocol
    /// violation and lands in <see cref="ProtocolViolations"/> instead.</summary>
    public IReadOnlyList<HelloFrame> AcceptedHellos => hellos.ToArray();

    /// <summary>The most recently accepted HELLO, or <c>null</c> if the client has not handshaked yet.</summary>
    public HelloFrame? LastHello => hellos.LastOrDefault();

    /// <summary>Every HELLO_ACK sent back, so a test can assert the ack carries the SERVER's own protocol
    /// range rather than echoing the client's.</summary>
    public IReadOnlyList<HelloAckFrame> HelloAcks => helloAcks.ToArray();

    /// <summary>The most recent HELLO_ACK the gateway sent, or <c>null</c> if it has not acked a handshake yet.</summary>
    public HelloAckFrame? LastHelloAck => helloAcks.LastOrDefault();

    /// <summary>Frames rejected as protocol violations, chiefly a mid-session HELLO.</summary>
    public IReadOnlyList<SessionEnvelope> ProtocolViolations => protocolViolations.ToArray();

    /// <summary>Handshakes on fresh sockets — the reconnect signal, advanced by every reauth-driven
    /// reconnect.</summary>
    public int ConnectionCount => Volatile.Read(ref connectionCount);

    internal void RecordConnectionHello(HelloFrame hello)
    {
        hellos.Enqueue(hello);
        Interlocked.Increment(ref connectionCount);
    }

    internal void RecordHelloAck(HelloAckFrame ack) => helloAcks.Enqueue(ack);

    internal void RecordProtocolViolation(SessionEnvelope envelope) => protocolViolations.Enqueue(envelope);

    internal void RecordFrame(RecordedFrame frame) => frames.Enqueue(frame);

    /// <summary>All inbound frames of the given <paramref name="type"/>.</summary>
    public IReadOnlyList<RecordedFrame> FramesOfType(SessionFrameType type) =>
        frames.Where(f => f.Type == type).ToArray();

    /// <summary>The frames belonging to the given zero-based connection ordinal.</summary>
    public IReadOnlyList<RecordedFrame> FramesForSession(int sessionOrdinal) =>
        frames.Where(f => f.SessionOrdinal == sessionOrdinal).ToArray();

    /// <summary>The SNAPSHOT payloads the client pushed (one per (re)connect if it honours the contract).</summary>
    public IReadOnlyList<SnapshotPayload> Snapshots() =>
        frames.Where(f => f.Type == SessionFrameType.Snapshot)
              .Select(f => SessionProtocol.TryReadPayload<SnapshotPayload>(f.Envelope).Payload)
              .Where(p => p is not null)
              .Select(p => p!)
              .ToArray();

    /// <summary>The CommandResponse payloads the client sent.</summary>
    public IReadOnlyList<AdapterCommandResponse> CommandResponses() =>
        frames.Where(f => f.Type == SessionFrameType.CommandResponse)
              .Select(f => SessionProtocol.TryReadPayload<AdapterCommandResponse>(f.Envelope).Payload)
              .Where(p => p is not null)
              .Select(p => p!)
              .ToArray();

    /// <summary>Whether a SNAPSHOT preceded the first incremental DATA in that connection. Vacuously true
    /// when the connection sent no DATA at all.</summary>
    public bool SnapshotPrecededDataInSession(int sessionOrdinal)
    {
        var ordered = FramesForSession(sessionOrdinal);
        var firstSnapshot = IndexOf(ordered, SessionFrameType.Snapshot);
        var firstData = IndexOf(ordered, SessionFrameType.Data);

        if (firstData < 0)
        {
            return true;
        }

        return firstSnapshot >= 0 && firstSnapshot < firstData;
    }

    /// <summary>Convenience: the snapshot-on-reconnect invariant held for every connection observed so far.</summary>
    public bool SnapshotPrecededDataInAllSessions() =>
        Enumerable.Range(0, ConnectionCount).All(SnapshotPrecededDataInSession);

    private static int IndexOf(IReadOnlyList<RecordedFrame> ordered, SessionFrameType type)
    {
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Type == type)
            {
                return i;
            }
        }

        return -1;
    }
}
