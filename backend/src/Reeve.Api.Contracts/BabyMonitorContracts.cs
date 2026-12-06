using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public sealed record BabyMonitorSoundOverride(
    [Range(1, 20)] int Count,
    [Range(1, 300)] int WindowSeconds,
    [Range(0.0, 1.0)] double MinConfidence);

/// <summary>Create and full-replace body. <c>SoundSensitivity</c> is <c>low</c>, <c>medium</c> or <c>high</c>.</summary>
public sealed record BabyMonitorProfileRequest(
    [Required] [StringLength(100)] [NoControlCharacters] string Name,
    Guid CameraDeviceId,
    [MaxItems(20)] IReadOnlyCollection<string> SoundClasses,
    [Required] [StringLength(16)] string SoundSensitivity,
    BabyMonitorSoundOverride? SoundOverride,
    bool MotionEnabled,
    [Range(5, 600)] int MotionMinSeconds,
    [Range(1, 60)] int QuietMinutes,
    [Range(1, 120)] int? ReminderMinutes,
    [MaxItems(100)] IReadOnlyCollection<Guid> MemberUserIds)
{
    /// <summary>Must equal the profile's current Version on update, or the save is refused as stale (409).</summary>
    public int? ExpectedVersion { get; init; }
}

public sealed record BabyMonitorProfileMemberResponse(Guid UserId, string DisplayName);

/// <summary><c>CameraName</c> is null when the camera was deleted or the caller cannot view it.</summary>
public sealed record BabyMonitorProfileResponse(
    Guid Id,
    string Name,
    Guid? CameraDeviceId,
    string? CameraName,
    IReadOnlyCollection<string> SoundClasses,
    string SoundSensitivity,
    BabyMonitorSoundOverride? SoundOverride,
    bool MotionEnabled,
    int MotionMinSeconds,
    int QuietMinutes,
    int? ReminderMinutes,
    IReadOnlyCollection<BabyMonitorProfileMemberResponse> Members,
    int Version,
    DateTimeOffset UpdatedAtUtc)
{
    /// <summary>Open error findings on the profile, for example 1 after its camera was replaced.</summary>
    public int ModelFindingCount { get; init; }
}

/// <summary><c>CameraAccess</c> is <c>full</c>, <c>time-limited</c> or <c>none</c>.</summary>
public sealed record BabyMonitorCandidateResponse(Guid UserId, string DisplayName, string CameraAccess);

public static class BabyMonitorSoundSensitivities
{
    public const string Low = "low";
    public const string Medium = "medium";
    public const string High = "high";
}

public static class BabyMonitorCameraAccess
{
    public const string Full = "full";
    public const string TimeLimited = "time-limited";
    public const string None = "none";
}

/// <summary>One live session of a profile, for the manager list. <c>DeviceTag</c> is the last four characters of the
/// installation id: enough to tell two phones of one user apart.</summary>
public sealed record BabyMonitorLiveSessionResponse(Guid SessionId, Guid UserId, string UserDisplayName, string DeviceTag);
