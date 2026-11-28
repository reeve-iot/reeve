using Android.Content;
using Android.OS;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

public sealed class AndroidWakeLock(Context context) : IWakeLock
{
    private readonly object sync = new();
    private PowerManager.WakeLock? wakeLock;

    public void Acquire()
    {
        lock (sync)
        {
            wakeLock ??= CreateLock();
            if (wakeLock is { IsHeld: false })
            {
                wakeLock.Acquire();
            }
        }
    }

    public void Release()
    {
        lock (sync)
        {
            if (wakeLock is { IsHeld: true })
            {
                wakeLock.Release();
            }
        }
    }

    private PowerManager.WakeLock? CreateLock()
    {
        var power = (PowerManager?)context.GetSystemService(Context.PowerService);
        var created = power?.NewWakeLock(WakeLockFlags.Partial, "reeve:babymonitor");
        created?.SetReferenceCounted(false);
        return created;
    }
}
