namespace Reeve.Mobile.Core.Services;

public sealed class BiometricResumeLock
{
    public static readonly TimeSpan AwayInterval = TimeSpan.FromMinutes(5);

    private readonly TimeProvider clock;
    private long? backgroundedAt;

    public BiometricResumeLock(TimeProvider clock)
    {
        this.clock = clock;
    }

    public void Backgrounded() => backgroundedAt ??= clock.GetTimestamp();

    public bool ConsumeResumeIsDue()
    {
        if (backgroundedAt is not { } at)
        {
            return false;
        }

        backgroundedAt = null;
        return clock.GetElapsedTime(at) >= AwayInterval;
    }
}
