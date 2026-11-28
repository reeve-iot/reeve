using Reeve.Domain.Entities;

namespace Reeve.Application.BabyMonitor.Evaluation;

public static class BabyMonitorTimings
{
    public static readonly TimeSpan ReRingInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MotionStuckAfter = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MotionSampleGap = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan StaleInputAge = TimeSpan.FromSeconds(60);
}

public sealed record BabyMonitorRules(
    Guid ProfileId,
    int ProfileVersion,
    Guid? CameraDeviceId,
    IReadOnlySet<string> SoundClasses,
    int SoundCount,
    TimeSpan SoundWindow,
    double SoundMinConfidence,
    bool MotionEnabled,
    TimeSpan MotionMinDuration,
    TimeSpan QuietPeriod,
    TimeSpan? ReminderInterval)
{
    public static BabyMonitorRules From(BabyMonitorProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var (count, window, minConfidence) = profile.SoundOverrideCount is { } overrideCount
            ? (overrideCount, TimeSpan.FromSeconds(profile.SoundOverrideWindowSeconds!.Value), profile.SoundOverrideMinConfidence!.Value)
            : Preset(profile.SoundSensitivity);

        return new BabyMonitorRules(
            profile.Id,
            profile.Version,
            profile.CameraDeviceId,
            new HashSet<string>(profile.SoundClasses, StringComparer.OrdinalIgnoreCase),
            count,
            window,
            minConfidence,
            profile.MotionEnabled,
            TimeSpan.FromSeconds(profile.MotionMinSeconds),
            TimeSpan.FromMinutes(profile.QuietMinutes),
            profile.ReminderMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null);
    }

    private static (int Count, TimeSpan Window, double MinConfidence) Preset(BabyMonitorSoundSensitivity sensitivity)
        => sensitivity switch
        {
            BabyMonitorSoundSensitivity.Low => (3, TimeSpan.FromSeconds(15), 0.7),
            BabyMonitorSoundSensitivity.High => (1, TimeSpan.Zero, 0.5),
            _ => (2, TimeSpan.FromSeconds(10), 0.6),
        };
}
