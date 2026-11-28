using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiLocationReportingHost(
    GpsTrackingService gpsTrackingService,
    BackgroundLocationReporter locationReporter,
    ILocationPermissionService locationPermissionService) : ILocationReportingHost
{
    public bool IsPolling => gpsTrackingService.IsRunning;

    public void StartPolling() => gpsTrackingService.Start();

    public void StopPolling()
    {
        gpsTrackingService.Stop();
        locationReporter.ClearPending();
    }

    public void RequestBackgroundAccess()
    {
#if ANDROID
        _ = locationPermissionService.RequestBackgroundLocationPermissionAsync();
#endif
    }
}
