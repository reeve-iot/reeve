namespace Reeve.Domain.Entities;

public enum BabyMonitorSoundSensitivity
{
    Low,
    Medium,
    High,
}

public sealed record BabyMonitorSoundOverrideSettings(int Count, int WindowSeconds, double MinConfidence);

public static class BabyMonitorSoundLimits
{
    public const int RepeatWindowSeconds = 2;
}

public sealed record BabyMonitorProfileSettings(
    string Name,
    Guid CameraDeviceId,
    IReadOnlyCollection<string> SoundClasses,
    BabyMonitorSoundSensitivity SoundSensitivity,
    BabyMonitorSoundOverrideSettings? SoundOverride,
    bool MotionEnabled,
    int MotionMinSeconds,
    int QuietMinutes,
    int? ReminderMinutes);

public sealed record BabyMonitorMembershipChange(
    IReadOnlyList<BabyMonitorProfileMember> Added,
    IReadOnlyList<BabyMonitorProfileMember> Removed);

public sealed class BabyMonitorProfile
{
    public const int MaxNameLength = 100;

    public const int MaxSoundClassLength = 64;

    public const int MaxSoundClasses = 20;

    private readonly List<BabyMonitorProfileMember> members = [];

    private BabyMonitorProfile()
    {
    }

    public BabyMonitorProfile(Guid id, Guid createdByUserId, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Profile id is required.", nameof(id)) : id;
        CreatedByUserId = createdByUserId;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = null!;

    public Guid? CameraDeviceId { get; private set; }

    public string[] SoundClasses { get; private set; } = [];

    public BabyMonitorSoundSensitivity SoundSensitivity { get; private set; } = BabyMonitorSoundSensitivity.Medium;

    public int? SoundOverrideCount { get; private set; }

    public int? SoundOverrideWindowSeconds { get; private set; }

    public double? SoundOverrideMinConfidence { get; private set; }

    public bool MotionEnabled { get; private set; }

    public int MotionMinSeconds { get; private set; }

    public int QuietMinutes { get; private set; }

    public int? ReminderMinutes { get; private set; }

    public int Version { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public IReadOnlyCollection<BabyMonitorProfileMember> Members => members;

    public void Configure(BabyMonitorProfileSettings settings, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var name = string.IsNullOrWhiteSpace(settings.Name)
            ? throw new ArgumentException("Name is required.", nameof(settings))
            : settings.Name.Trim();
        if (name.Length > MaxNameLength)
        {
            throw new ArgumentException($"Name must be at most {MaxNameLength} characters.", nameof(settings));
        }

        if (name.Any(char.IsControl))
        {
            throw new ArgumentException("Name must not contain control characters.", nameof(settings));
        }

        if (settings.CameraDeviceId == Guid.Empty)
        {
            throw new ArgumentException("A camera is required.", nameof(settings));
        }

        var soundClasses = NormaliseSoundClasses(settings.SoundClasses);
        if (soundClasses.Length == 0 && !settings.MotionEnabled)
        {
            throw new ArgumentException("A profile must react to at least one sound class or to motion.", nameof(settings));
        }

        RequireRange(settings.MotionMinSeconds, 5, 600, "Motion duration (seconds)");
        RequireRange(settings.QuietMinutes, 1, 60, "Quiet period (minutes)");
        if (settings.ReminderMinutes is { } reminder)
        {
            RequireRange(reminder, 1, 120, "Reminder interval (minutes)");
        }

        if (settings.SoundOverride is { } soundOverride)
        {
            RequireRange(soundOverride.Count, 1, 20, "Detections");
            RequireRange(soundOverride.WindowSeconds, 1, 300, "Window (seconds)");
            var maxCount = (soundOverride.WindowSeconds + BabyMonitorSoundLimits.RepeatWindowSeconds - 1) / BabyMonitorSoundLimits.RepeatWindowSeconds;
            if (soundOverride.Count > maxCount)
            {
                throw new ArgumentException($"Detections cannot exceed {maxCount} for this window.", nameof(settings));
            }

            if (!double.IsFinite(soundOverride.MinConfidence) || soundOverride.MinConfidence is < 0 or > 1)
            {
                throw new ArgumentException("Minimum confidence must be between 0 and 1.", nameof(settings));
            }
        }

        if (Holds(name, soundClasses, settings))
        {
            return;
        }

        Name = name;
        CameraDeviceId = settings.CameraDeviceId;
        SoundClasses = soundClasses;
        SoundSensitivity = settings.SoundSensitivity;
        SoundOverrideCount = settings.SoundOverride?.Count;
        SoundOverrideWindowSeconds = settings.SoundOverride?.WindowSeconds;
        SoundOverrideMinConfidence = settings.SoundOverride?.MinConfidence;
        MotionEnabled = settings.MotionEnabled;
        MotionMinSeconds = settings.MotionMinSeconds;
        QuietMinutes = settings.QuietMinutes;
        ReminderMinutes = settings.ReminderMinutes;
        Version++;
        UpdatedAtUtc = nowUtc;
    }

    private bool Holds(string name, string[] soundClasses, BabyMonitorProfileSettings settings) =>
        (Name, CameraDeviceId, SoundSensitivity, SoundOverrideCount, SoundOverrideWindowSeconds, SoundOverrideMinConfidence,
            MotionEnabled, MotionMinSeconds, QuietMinutes, ReminderMinutes)
        == (name, settings.CameraDeviceId, settings.SoundSensitivity, settings.SoundOverride?.Count, settings.SoundOverride?.WindowSeconds,
            settings.SoundOverride?.MinConfidence, settings.MotionEnabled, settings.MotionMinSeconds, settings.QuietMinutes,
            settings.ReminderMinutes)
        && SoundClasses.SequenceEqual(soundClasses);

    public BabyMonitorMembershipChange SetMembers(IEnumerable<Guid> userIds)
    {
        ArgumentNullException.ThrowIfNull(userIds);

        var wanted = userIds.Where(id => id != Guid.Empty).ToHashSet();
        var removed = members.Where(member => !wanted.Contains(member.UserId)).ToList();
        var added = wanted
            .Where(userId => members.All(member => member.UserId != userId))
            .Select(userId => new BabyMonitorProfileMember(Id, userId))
            .ToList();

        members.RemoveAll(removed.Contains);
        members.AddRange(added);
        if (added.Count > 0 || removed.Count > 0)
        {
            Version++;
        }

        return new BabyMonitorMembershipChange(added, removed);
    }

    private static string[] NormaliseSoundClasses(IReadOnlyCollection<string>? soundClasses)
    {
        var result = new List<string>();
        foreach (var raw in soundClasses ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var soundClass = raw.Trim();
            if (soundClass.Length > MaxSoundClassLength)
            {
                throw new ArgumentException($"A sound class must be at most {MaxSoundClassLength} characters.", nameof(soundClasses));
            }

            if (soundClass.Any(char.IsControl))
            {
                throw new ArgumentException("A sound class must not contain control characters.", nameof(soundClasses));
            }

            if (soundClass.Contains(','))
            {
                throw new ArgumentException("A sound class must not contain a comma.", nameof(soundClasses));
            }

            if (!result.Contains(soundClass, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(soundClass);
            }
        }

        return result.Count > MaxSoundClasses
            ? throw new ArgumentException($"At most {MaxSoundClasses} sound classes.", nameof(soundClasses))
            : [.. result];
    }

    private static void RequireRange(int value, int min, int max, string label)
    {
        if (value < min || value > max)
        {
            throw new ArgumentException($"{label} must be between {min} and {max}.");
        }
    }
}

public sealed class BabyMonitorProfileMember
{
    private BabyMonitorProfileMember()
    {
    }

    public BabyMonitorProfileMember(Guid profileId, Guid userId)
    {
        ProfileId = profileId;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
    }

    public Guid ProfileId { get; private set; }

    public Guid UserId { get; private set; }
}
