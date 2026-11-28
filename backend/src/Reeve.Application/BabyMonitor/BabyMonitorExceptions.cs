namespace Reeve.Application.BabyMonitor;

public sealed class BabyMonitorDisabledException()
    : Exception("The baby monitor is turned off for this household.")
{
    public const string ErrorCode = "baby-monitor-disabled";
}

public sealed class BabyMonitorProfileNotFoundException(Guid profileId)
    : Exception($"Baby monitor profile '{profileId}' was not found.")
{
    public Guid ProfileId { get; } = profileId;
}

public sealed class BabyMonitorCameraInvalidException()
    : ArgumentException("Choose a camera you can view.");

public sealed class BabyMonitorProfileConflictException()
    : Exception("The profile changed while saving; reload and try again.");

public sealed class BabyMonitorSessionUnknownException() : Exception("This baby monitor session is no longer known; start a new one.")
{
    public const string ErrorCode = "baby-monitor-session-unknown";
}

public sealed class BabyMonitorAccessRevokedException() : Exception("You can no longer use this baby monitor.")
{
    public const string ErrorCode = "baby-monitor-access-revoked";
}

public sealed class BabyMonitorUnavailableException(Exception innerException) : Exception("The baby monitor is temporarily unavailable.", innerException)
{
    public const string ErrorCode = "baby-monitor-unavailable";
}

public sealed class BabyMonitorSessionLimitException() : Exception("This profile already has the maximum number of running sessions.")
{
    public const string ErrorCode = "baby-monitor-session-limit";
}

public sealed class BabyMonitorEpisodeNotCurrentException(Guid episodeId)
    : Exception($"Episode '{episodeId}' is no longer the current one.")
{
    public const string ErrorCode = "baby-monitor-episode-not-current";
}

public sealed class BabyMonitorTestAlertRateLimitedException()
    : Exception("A test alarm was sent moments ago; try again shortly.")
{
    public const string ErrorCode = "baby-monitor-test-rate-limited";
}
