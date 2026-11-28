namespace Reeve.Mobile.Core.BabyMonitor;

public interface IBabyMonitorShortcut
{
    Task SetOfferedAsync(bool offered);
}

public static class BabyMonitorShortcuts
{
    public const string ReservedId = "baby-monitor";

    public const string Label = "Baby monitor";
}
