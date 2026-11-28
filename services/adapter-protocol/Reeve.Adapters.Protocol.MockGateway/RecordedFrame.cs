using Reeve.Adapters.Protocol.Session;

namespace Reeve.Adapters.Protocol.MockGateway;

/// <summary>One inbound frame with its arrival time, so assertions can reason about ordering and
/// cadence. <c>SessionOrdinal</c> counts connections, making per-session invariants assertable.</summary>
public sealed record RecordedFrame(SessionEnvelope Envelope, DateTimeOffset ReceivedAtUtc, int SessionOrdinal)
{
    /// <summary>The frame's type discriminator (convenience over <c>Envelope.Type</c>).</summary>
    public SessionFrameType Type => Envelope.Type;

    /// <summary>The frame's <c>messageId</c> (convenience over <c>Envelope.MessageId</c>).</summary>
    public string MessageId => Envelope.MessageId;
}
