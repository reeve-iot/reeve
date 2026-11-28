namespace Reeve.Mobile.Core.Android;

public static class WidgetRefresh
{
    public static readonly TimeSpan WidgetRefreshInterval = TimeSpan.FromMinutes(15);

    private const int MaxPushRendersPerRefreshInterval = 90;

    public static readonly TimeSpan MinimumPushRenderInterval =
        WidgetRefreshInterval / MaxPushRendersPerRefreshInterval;

    public static readonly TimeSpan StaleAfter = WidgetRefreshInterval;
}
