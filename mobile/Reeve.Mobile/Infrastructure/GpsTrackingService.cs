using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Infrastructure;

public sealed class GpsTrackingService
{
    private readonly BackgroundLocationReporter locationReporter;
    private readonly ISessionManager sessionManager;
    private readonly IGeolocationService geolocationService;
    private readonly ILocationPermissionService locationPermissionService;
    private readonly GpsPollingPolicy pollingPolicy;
    private CancellationTokenSource? cts;
    private LocationInfo? lastKnownLocation;
    private LocationInfo? previousKnownLocation;

    public TimeSpan PollingInterval
    {
        get => pollingPolicy.NormalInterval;
        set => pollingPolicy.NormalInterval = value;
    }

    public GpsTrackingService(
        BackgroundLocationReporter locationReporter,
        ISessionManager sessionManager,
        IGeolocationService geolocationService,
        ILocationPermissionService locationPermissionService)
    {
        this.locationReporter = locationReporter;
        this.sessionManager = sessionManager;
        this.geolocationService = geolocationService;
        this.locationPermissionService = locationPermissionService;
        pollingPolicy = new GpsPollingPolicy();
    }

    public LocationInfo? LastKnownLocation => lastKnownLocation;

    public bool IsRunning => Volatile.Read(ref cts) is not null;

    public void Start()
    {
        if (cts is not null) return;
        var source = new CancellationTokenSource();
        cts = source;
        _ = RunTrackingAsync(source);
    }

    public void Stop()
    {
        cts?.Cancel();
        cts = null;
    }

    private async Task RunTrackingAsync(CancellationTokenSource source)
    {
        try
        {
            await TrackAsync(source.Token);
        }
        finally
        {
            Interlocked.CompareExchange(ref cts, null, source);
        }
    }

    private async Task TrackAsync(CancellationToken cancellationToken)
    {
        var hasPermission = await locationPermissionService.HasFineLocationPermissionAsync(cancellationToken);
        if (!hasPermission)
        {
            hasPermission = await locationPermissionService.RequestLocationPermissionsAsync(cancellationToken);
        }

        if (!hasPermission)
        {
            System.Diagnostics.Debug.WriteLine("GPS Tracking: location permission not granted — tracking not started.");
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (sessionManager.IsAuthenticated)
                {
                    var sessionEpoch = sessionManager.SessionEpoch;
                    var location = await geolocationService.GetCurrentLocationAsync(cancellationToken);
                    if (location is not null)
                    {
                        previousKnownLocation = lastKnownLocation;
                        lastKnownLocation = location;
                        await locationReporter.ReportAsync(location, sessionEpoch, cancellationToken);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"GPS Tracking error: {ex.Message}");
            }

            try
            {
                var delay = ComputeAdaptiveDelay();
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private TimeSpan ComputeAdaptiveDelay()
    {
        double batteryLevel = -1;
        var isCharging = false;

        try
        {
            batteryLevel = Battery.Default.ChargeLevel;
            var batteryState = Battery.Default.State;
            isCharging = batteryState is BatteryState.Charging or BatteryState.Full;
        }
        catch
        {
        }

        return pollingPolicy.ComputeDelay(batteryLevel, isCharging, lastKnownLocation, previousKnownLocation);
    }
}
