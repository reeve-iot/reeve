namespace Reeve.Infrastructure.Workloads.Gateway;

public static class HeartbeatPolicy
{
    public const int DefaultHeartbeatSeconds = 30;

    public static readonly TimeSpan MinLivenessTimeout = TimeSpan.FromSeconds(90);

    public const int MissedHeartbeatMultiplier = 3;

    public static TimeSpan LivenessTimeout(int? heartbeatSeconds)
    {
        var hb = heartbeatSeconds is > 0 ? heartbeatSeconds.Value : DefaultHeartbeatSeconds;
        var scaled = TimeSpan.FromSeconds((double)hb * MissedHeartbeatMultiplier);
        return scaled > MinLivenessTimeout ? scaled : MinLivenessTimeout;
    }

    public const int StalledDispatchLivenessWindows = 3;

    public static TimeSpan StalledDispatchTimeout(int? heartbeatSeconds) =>
        LivenessTimeout(heartbeatSeconds) * StalledDispatchLivenessWindows;

    public static bool IsTimedOut(DateTimeOffset lastActivityUtc, DateTimeOffset nowUtc, int? heartbeatSeconds) =>
        nowUtc - lastActivityUtc > LivenessTimeout(heartbeatSeconds);
}
