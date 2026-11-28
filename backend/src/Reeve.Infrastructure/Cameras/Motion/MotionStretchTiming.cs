using Reeve.Contracts;

namespace Reeve.Infrastructure.Cameras.Motion;

internal static class MotionStretchTiming
{
    public static readonly TimeSpan ProbeEvery = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan ProbeGrace = TimeSpan.FromSeconds(10);

    public const int ProbeBatch = 32;

    public static readonly TimeSpan ClaimLifetime = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan PredecessorWait = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan PredecessorPoll = TimeSpan.FromMilliseconds(100);

    public static readonly TimeSpan HeartbeatTolerance = TimeSpan.FromMilliseconds(250);

    public static readonly TimeSpan MinimumRearm = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan BackoffStart = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BackoffCap = TimeSpan.FromSeconds(30);

    public static TimeSpan RearmDelay(DateTimeOffset now, DateTimeOffset expectedEnd, TimeSpan gateKeyLifetime) =>
        Max(Max(expectedEnd - now, gateKeyLifetime), MinimumRearm);

    public static DateTimeOffset? EndImpliedByGateKey(DateTimeOffset now, TimeSpan gateKeyLifetime, DateTimeOffset expectedEnd)
    {
        var end = now + (gateKeyLifetime < CameraMotionReporting.Hold ? gateKeyLifetime : CameraMotionReporting.Hold);
        return end - expectedEnd > HeartbeatTolerance ? end : null;
    }

    public static TimeSpan Backoff(int failures)
    {
        var doublings = Math.Clamp(failures - 1, 0, 5);
        var delay = TimeSpan.FromTicks(BackoffStart.Ticks << doublings);
        return delay < BackoffCap ? delay : BackoffCap;
    }

    public static DateTimeOffset ProbeCutoff(DateTimeOffset now) => now - ProbeGrace;

    public static DateTimeOffset LastHeartbeat(DateTimeOffset expectedEnd) => expectedEnd - CameraMotionReporting.Hold;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a >= b ? a : b;
}
