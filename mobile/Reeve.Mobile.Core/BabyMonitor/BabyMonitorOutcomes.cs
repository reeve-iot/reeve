namespace Reeve.Mobile.Core.BabyMonitor;

public enum ApiOutcomeKind
{
    Ok, Disabled, SessionUnknown, AccessRevoked, ProfileGone, SessionLimit, EpisodeNotCurrent, RateLimited,
    Unavailable, Unauthorized, NetworkFailure, OtherFailure, WriteRefused, WriteUnconfirmed,
}

public enum BabyMonitorEndpoint { Mine, StartSession, Heartbeat, EndSession, State, Acknowledge, TestAlert }

public sealed record ApiOutcome<T>(ApiOutcomeKind Kind, T? Value) where T : class
{
    public static ApiOutcome<T> Ok(T value) => new(ApiOutcomeKind.Ok, value);

    public static ApiOutcome<T> Failed(ApiOutcomeKind kind) => new(kind, null);
}

public static class BabyMonitorErrorCodes
{
    public const string Disabled = "baby-monitor-disabled";
    public const string SessionUnknown = "baby-monitor-session-unknown";
    public const string AccessRevoked = "baby-monitor-access-revoked";
    public const string SessionLimit = "baby-monitor-session-limit";
    public const string EpisodeNotCurrent = "baby-monitor-episode-not-current";
}

public static class BabyMonitorOutcomes
{
    public static ApiOutcomeKind Classify(BabyMonitorEndpoint endpoint, int? status, string? errorCode)
    {
        if (status is not { } code)
        {
            return ApiOutcomeKind.NetworkFailure;
        }

        if (code is >= 200 and < 300)
        {
            return ApiOutcomeKind.Ok;
        }

        if (code == 401)
        {
            return ApiOutcomeKind.Unauthorized;
        }

        switch (code, errorCode)
        {
            case (409, BabyMonitorErrorCodes.Disabled): return ApiOutcomeKind.Disabled;
            case (404, BabyMonitorErrorCodes.SessionUnknown): return ApiOutcomeKind.SessionUnknown;
            case (403, BabyMonitorErrorCodes.AccessRevoked): return ApiOutcomeKind.AccessRevoked;
            case (409, BabyMonitorErrorCodes.SessionLimit): return ApiOutcomeKind.SessionLimit;
            case (409, BabyMonitorErrorCodes.EpisodeNotCurrent): return ApiOutcomeKind.EpisodeNotCurrent;
        }

        if (code == 429)
        {
            return ApiOutcomeKind.RateLimited;
        }

        if (code == 404 && endpoint is BabyMonitorEndpoint.Mine or BabyMonitorEndpoint.StartSession
                or BabyMonitorEndpoint.State or BabyMonitorEndpoint.Acknowledge)
        {
            return ApiOutcomeKind.ProfileGone;
        }

        return code >= 500 ? ApiOutcomeKind.Unavailable : ApiOutcomeKind.OtherFailure;
    }
}
