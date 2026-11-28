using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal readonly record struct ObservationApplyResult(ObservationStreamEntry? Deliver, ObservationGapReason? Gap);

internal sealed class ObservationChainFollower(string localOpt)
{
    public StreamId Position { get; private set; }

    public Guid CurrentSession { get; private set; }

    public long LastQ { get; private set; }

    public StreamId SessionStartId { get; private set; }

    public StreamId? OpenGapAt { get; private set; }

    public ObservationGapReason? OpenGapReason { get; private set; }

    public bool OptOk { get; private set; } = true;

    private bool _optFromMarker;

    public bool Complete { get; private set; }

    public ObservationApplyResult Apply(ObservationStreamEntry entry, Func<Guid, long, bool> producedHere)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(producedHere);
        if (entry.Id > Position) Position = entry.Id;
        var result = entry.Kind switch
        {
            ObservationEntryKind.Open => ApplyOpen(entry),
            ObservationEntryKind.Close => ApplyClose(entry),
            _ => ApplyData(entry, producedHere),
        };
        if (result.Gap is { } reason) Record(reason, entry.Id);
        return result;
    }

    public void Restore(ObservationCheckpointRecord checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var behindTheGap = OpenGapAt is { } at && checkpoint.ResumeId < at;
        Position = checkpoint.ResumeId;
        SessionStartId = checkpoint.ResumeId;
        CurrentSession = checkpoint.SessionId;
        LastQ = checkpoint.Q;
        Complete = !behindTheGap && checkpoint.Complete;
        _optFromMarker = false;
        if (behindTheGap) return;
        OpenGapAt = null;
        OpenGapReason = null;
    }

    public void SetOpt(string? ownerOpt)
    {
        if (_optFromMarker) return;
        OptOk = !string.IsNullOrEmpty(ownerOpt) && ownerOpt != ObservationOptIn.OffOpt && ownerOpt == localOpt;
        if (!OptOk) Record(ObservationGapReason.NotReplicated, Position);
    }

    public void OpenGap(ObservationGapReason reason, StreamId at) => Record(reason, at);

    public void Rewind(StreamId to) => Position = to < SessionStartId ? SessionStartId : to;

    private ObservationApplyResult ApplyOpen(ObservationStreamEntry entry)
    {
        var marker = entry.Marker;
        var gap = marker is null ? ObservationGapReason.ChainBroken
            : marker.Prior != CurrentSession ? ObservationGapReason.ChainBroken
            : LastQ < marker.PriorLastQ ? ObservationGapReason.TrimmedPast
            : !marker.PriorClosed ? ObservationGapReason.SessionEndedUnclean
            : (ObservationGapReason?)null;

        OptOk = marker is not null && marker.Opt != ObservationOptIn.OffOpt && marker.Opt == localOpt;
        _optFromMarker = marker is not null;
        SessionStartId = entry.Id;
        CurrentSession = entry.Session;
        LastQ = 0;
        return new ObservationApplyResult(null, OptOk ? gap : gap ?? ObservationGapReason.NotReplicated);
    }

    private ObservationApplyResult ApplyClose(ObservationStreamEntry entry)
    {
        if (entry.Session != CurrentSession) return new ObservationApplyResult(null, ObservationGapReason.ChainBroken);
        var last = entry.Marker?.Last ?? 0;
        return new ObservationApplyResult(null, LastQ < last ? ObservationGapReason.SequenceJump : null);
    }

    private ObservationApplyResult ApplyData(ObservationStreamEntry entry, Func<Guid, long, bool> producedHere)
    {
        if (entry.Undecodable) return new ObservationApplyResult(null, ObservationGapReason.ChainBroken);

        var foreign = entry.Session != CurrentSession;
        if (!foreign && entry.Q <= LastQ) return new ObservationApplyResult(null, null);

        var gap = foreign ? ObservationGapReason.ChainBroken
            : entry.Drop != ObservationDrop.None ? DropGap(entry.Drop)
            : entry.Q > LastQ + 1 ? ObservationGapReason.SequenceJump
            : (ObservationGapReason?)null;
        if (foreign) SessionStartId = entry.Id;
        CurrentSession = entry.Session;
        LastQ = entry.Q;
        var deliver = OptOk && entry.Drop == ObservationDrop.None && !producedHere(entry.Session, entry.Q) ? entry : null;
        return new ObservationApplyResult(deliver, gap);
    }

    private static ObservationGapReason DropGap(ObservationDrop drop) => drop switch
    {
        ObservationDrop.TooLarge => ObservationGapReason.EntryTooLarge,
        ObservationDrop.Overflow => ObservationGapReason.WriterOverflow,
        ObservationDrop.Paused => ObservationGapReason.WriterPaused,
        _ => ObservationGapReason.ChainBroken,
    };

    private void Record(ObservationGapReason reason, StreamId at)
    {
        Complete = false;
        if (OpenGapAt is not null) return;
        OpenGapAt = at;
        OpenGapReason = reason;
    }
}
