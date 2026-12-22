namespace Reeve.Application.BabyMonitor.Evaluation;

using Reeve.Contracts;

public enum BabyMonitorVerdict { Ok, Failing }

public sealed record BabyMonitorSignalState(bool Raised, DateTimeOffset? FailingSince, DateTimeOffset? OkSince, DateTimeOffset? LastObservedAt)
{
    public static BabyMonitorSignalState Initial { get; } = new(false, null, null, null);
}

public sealed record BabyMonitorHealthState(Guid? CameraDeviceId, BabyMonitorSignalState Availability, BabyMonitorSignalState Picture)
{
    public BabyMonitorSignalState Listening { get; init; } = BabyMonitorSignalState.Initial;

    public static BabyMonitorHealthState Initial(Guid? cameraDeviceId) => new(cameraDeviceId, BabyMonitorSignalState.Initial, BabyMonitorSignalState.Initial);

    public IReadOnlyList<string> Reasons()
    {
        var reasons = new List<string>(3);
        if (Availability.Raised) reasons.Add(BabyMonitorReasons.CameraOffline);
        if (Picture.Raised) reasons.Add(BabyMonitorReasons.NoPicture);
        if (Listening.Raised) reasons.Add(BabyMonitorReasons.NotListening);
        return reasons;
    }
}

public sealed record BabyMonitorHealthObservations(bool HasLiveSession, BabyMonitorVerdict? Availability, BabyMonitorVerdict? Picture, BabyMonitorVerdict? Listening);

public sealed record BabyMonitorHealthTimings(TimeSpan FailingFor, TimeSpan AvailabilityGap, TimeSpan PictureGap, TimeSpan ListeningGap)
{
    public TimeSpan ClearAfter => FailingFor / 2;
}

public sealed record BabyMonitorHealthStep(BabyMonitorHealthState State, IReadOnlyList<string> Raised);

public static class BabyMonitorHealthMachine
{
    public static BabyMonitorHealthStep Run(BabyMonitorHealthState? state, Guid? cameraDeviceId,
        BabyMonitorHealthObservations observations, BabyMonitorHealthTimings timings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(timings);
        if (!observations.HasLiveSession) return new(BabyMonitorHealthState.Initial(cameraDeviceId), []);
        if (state is null || state.CameraDeviceId != cameraDeviceId) state = BabyMonitorHealthState.Initial(cameraDeviceId);

        var raised = new List<string>();
        var (availability, availabilityRaised) = Observe(state.Availability, observations.Availability, timings.AvailabilityGap, timings, now);
        if (availabilityRaised) raised.Add(BabyMonitorReasons.CameraOffline);
        var (picture, pictureRaised) = Observe(state.Picture, observations.Picture, timings.PictureGap, timings, now);
        if (pictureRaised) raised.Add(BabyMonitorReasons.NoPicture);
        var (listening, listeningRaised) = Observe(state.Listening, observations.Listening, timings.ListeningGap, timings, now);
        if (listeningRaised) raised.Add(BabyMonitorReasons.NotListening);
        return new(state with { Availability = availability, Picture = picture, Listening = listening }, raised);
    }

    private static (BabyMonitorSignalState Next, bool RaisedNow) Observe(BabyMonitorSignalState signal, BabyMonitorVerdict? verdict,
        TimeSpan gap, BabyMonitorHealthTimings timings, DateTimeOffset now)
    {
        if (verdict is not { } seen) return (signal, false);
        if (signal.LastObservedAt is { } last && (now - last > gap || now < last)) signal = signal with { FailingSince = null, OkSince = null };
        signal = signal with { LastObservedAt = now };
        if (seen == BabyMonitorVerdict.Failing)
        {
            signal = signal with { FailingSince = signal.FailingSince ?? now, OkSince = null };
            return !signal.Raised && now - signal.FailingSince.Value >= timings.FailingFor
                ? (signal with { Raised = true }, true)
                : (signal, false);
        }

        signal = signal with { OkSince = signal.OkSince ?? now };
        return (signal.Raised || signal.FailingSince is not null) && now - signal.OkSince.Value >= timings.ClearAfter
            ? (signal with { Raised = false, FailingSince = null }, false)
            : (signal, false);
    }
}
