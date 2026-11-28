using Reeve.Contracts;

namespace Reeve.Mobile.Core.BabyMonitor;

public static class BabyMonitorLiveness
{
    public static bool IsEvaluatorStale(BabyMonitorStateResponse state, DateTimeOffset? sessionStartServerTime, TimeSpan staleAfter)
    {
        var baseline = Later(state.EvaluatorLastCommittedAtUtc, sessionStartServerTime);
        return baseline is { } at && state.ServerTimeUtc - at > staleAfter;
    }

    public static bool IsFault(string reason) => reason != BabyMonitorReasons.MotionStuck;

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b)
        => a is null ? b : b is null ? a : a > b ? a : b;
}
