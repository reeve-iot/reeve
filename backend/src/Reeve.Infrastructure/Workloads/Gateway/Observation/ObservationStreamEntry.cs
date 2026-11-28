namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public enum ObservationEntryKind { Data, Open, Close }

public sealed record ObservationMarker(Guid Prior, long PriorLastQ, bool PriorClosed, string Opt, long Last);

public sealed record ObservationStreamEntry(
    StreamId Id,
    ObservationEntryKind Kind,
    Guid Session,
    long Q,
    string FrameKind,
    string MessageId,
    long ReceivedAtMs,
    ObservationDrop Drop,
    string? PayloadJson,
    ObservationMarker? Marker)
{
    public bool Undecodable { get; init; }
}

public sealed record ObservationCursorBatch(IReadOnlyDictionary<Guid, ObservationCursor?> Cursors, DateTimeOffset RedisTime);
