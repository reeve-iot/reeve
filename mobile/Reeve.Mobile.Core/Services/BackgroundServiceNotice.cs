using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed record BackgroundServiceNotice(string Title, string Text)
{
    public static BackgroundServiceNotice For(BackgroundJobs jobs) => jobs switch
    {
        _ when jobs.HasFlag(BackgroundJobs.Location) && jobs.HasFlag(BackgroundJobs.BabyMonitor) => new(
            "Reeve is sharing your location",
            "The baby monitor is on and alerts reach this phone. Your household can see where it is."),
        _ when jobs.HasFlag(BackgroundJobs.BabyMonitor) => new(
            "Baby monitor is on",
            "Alarms ring on this phone. Household alerts also reach it while the monitor runs."),
        BackgroundJobs.Location | BackgroundJobs.Delivery => new(
            "Reeve is sharing your location",
            "Alerts reach this phone while the app is closed. Change in Settings."),
        BackgroundJobs.Location => new(
            "Reeve is sharing your location",
            "Your household can see where this phone is. Change in Settings."),
        _ => new(
            "Reeve can reach this phone",
            "Alerts arrive while the app is closed. Change in Settings."),
    };
}
