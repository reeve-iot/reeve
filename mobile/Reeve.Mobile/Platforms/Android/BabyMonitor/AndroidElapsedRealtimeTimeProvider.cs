using Android.OS;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

public sealed class AndroidElapsedRealtimeTimeProvider : TimeProvider
{
    public override long TimestampFrequency => 1_000_000_000;

    public override long GetTimestamp() => SystemClock.ElapsedRealtimeNanos();
}
