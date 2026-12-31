using Android.Appwidget;
using Android.Content;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Platforms.Android;

public sealed class AndroidWidgetUpdater : IWidgetUpdater, IDisposable
{
    private readonly Context context;
    private readonly Action<string> log;
    private readonly IDeviceUpdatesClient? deviceUpdates;

    private readonly SemaphoreSlim renderGate = new(1, 1);

    private readonly PushRefreshCoalescer pushRefresh;

    private volatile bool disposed;

    public AndroidWidgetUpdater(
        Context? context = null,
        Action<string>? log = null,
        IDeviceUpdatesClient? deviceUpdates = null)
    {
        this.context = context ?? global::Android.App.Application.Context;
        this.log = log ?? (message => System.Diagnostics.Debug.WriteLine($"AndroidWidgetUpdater: {message}"));
        this.deviceUpdates = deviceUpdates;
        this.pushRefresh = new PushRefreshCoalescer(RefreshAsync, this.log);

        if (deviceUpdates is null)
        {
            return;
        }

        deviceUpdates.DeviceStateChanged += OnDeviceStateChanged;
        deviceUpdates.DeviceDefinitionChanged += OnDeviceDefinitionChanged;
        deviceUpdates.DeviceAvailabilityChanged += OnDeviceAvailabilityChanged;

        deviceUpdates.ListRefreshDue += RequestPushRefresh;
    }

    public async Task RefreshAsync()
    {
        if (disposed)
        {
            return;
        }

        await renderGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ForgetSignedOutSnapshots();

            var manager = AppWidgetManager.GetInstance(context);
            if (manager is null)
            {
                log("AppWidgetManager is unavailable — nothing refreshed.");
                return;
            }

            var favourites = PlacedInstanceCount(manager, typeof(ReeveFavouritesWidgetProvider));
            if (favourites > 0)
            {
                await RenderAsync("favourites", () => ReeveFavouritesWidgetProvider.RefreshAllAsync())
                    .ConfigureAwait(false);
            }

            var presence = PlacedInstanceCount(manager, typeof(ReevePresenceWidgetProvider));
            if (presence > 0)
            {
                await RenderAsync("presence", () => ReevePresenceWidgetProvider.RefreshAllAsync(context))
                    .ConfigureAwait(false);
            }

            if (favourites == 0 && presence == 0)
            {
                log("no widget instances are placed — refresh skipped.");
            }
        }
        finally
        {
            renderGate.Release();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;

        if (deviceUpdates is not null)
        {
            deviceUpdates.DeviceStateChanged -= OnDeviceStateChanged;
            deviceUpdates.DeviceDefinitionChanged -= OnDeviceDefinitionChanged;
            deviceUpdates.DeviceAvailabilityChanged -= OnDeviceAvailabilityChanged;
            deviceUpdates.ListRefreshDue -= RequestPushRefresh;
        }
    }

    private void OnDeviceStateChanged(DeviceStateChangedEvent _) => RequestPushRefresh();

    private void OnDeviceDefinitionChanged(DeviceDefinitionChangedEvent _) => RequestPushRefresh();

    private void OnDeviceAvailabilityChanged(DeviceAvailabilityChangedEvent _) => RequestPushRefresh();

    private void RequestPushRefresh()
    {
        if (disposed)
        {
            return;
        }

        _ = pushRefresh.Request();
    }

    private void ForgetSignedOutSnapshots()
    {
        try
        {
            FavouritesWidgetSnapshotSource.ForgetIfSignedOut();
        }
        catch (Exception ex)
        {
            log($"could not evict the favourites snapshot — {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            ReevePresenceWidgetProvider.ForgetIfSignedOut();
        }
        catch (Exception ex)
        {
            log($"could not evict the presence snapshot — {ex.GetType().Name}: {ex.Message}");
        }
    }

    private int PlacedInstanceCount(AppWidgetManager manager, Type providerType)
    {
        try
        {
            var component = new ComponentName(context, Java.Lang.Class.FromType(providerType));
            return manager.GetAppWidgetIds(component)?.Length ?? 0;
        }
        catch (Exception ex)
        {
            log($"could not enumerate {providerType.Name} instances — {ex.GetType().Name}: {ex.Message}");
            return 0;
        }
    }

    private async Task RenderAsync(string widget, Func<Task> render)
    {
        try
        {
            await render().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log($"{widget} widget refresh failed — {ex.GetType().Name}: {ex.Message}");
        }
    }
}
