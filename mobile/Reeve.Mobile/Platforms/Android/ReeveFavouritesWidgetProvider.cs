using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Platforms.Android;

[BroadcastReceiver(Name = ComponentClassName, Exported = true, Label = "Favourites")]
[IntentFilter(new[] { "android.appwidget.action.APPWIDGET_UPDATE" })]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_favourites_info")]
public sealed class ReeveFavouritesWidgetProvider : AppWidgetProvider, IWidgetUpdater
{
    internal const string ComponentClassName = "dev.reeve_iot.mobile.ReeveFavouritesWidgetProvider";

    private const int TemplateRequestCode = 0x8401;

    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        if (context is null || appWidgetManager is null || appWidgetIds is null || appWidgetIds.Length == 0)
        {
            return;
        }

        var applicationContext = context.ApplicationContext ?? context;
        var pending = GoAsync();

        _ = Task.Run(async () =>
        {
            try
            {
                await RenderAsync(applicationContext, appWidgetManager, appWidgetIds, forceRefresh: true)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"OnUpdate failed — {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                pending?.Finish();
            }
        });
    }

    public override void OnDisabled(Context? context)
    {
        FavouritesWidgetSnapshotSource.Forget();
        base.OnDisabled(context);
    }

    public Task RefreshAsync() => RefreshAllAsync();

    internal static async Task RefreshAllAsync()
    {
        try
        {
            var context = global::Android.App.Application.Context;
            var manager = AppWidgetManager.GetInstance(context);
            var ids = manager?.GetAppWidgetIds(new ComponentName(context, ComponentClassName));
            if (manager is null || ids is null || ids.Length == 0)
            {
                return;
            }

            await RenderAsync(context, manager, ids, forceRefresh: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"RefreshAllAsync failed — {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task RenderAsync(
        Context context,
        AppWidgetManager manager,
        int[] appWidgetIds,
        bool forceRefresh)
    {
        var snapshot = await FavouritesWidgetSnapshotSource.GetAsync(forceRefresh).ConfigureAwait(false);

        foreach (var appWidgetId in appWidgetIds)
        {
            Render(context, manager, appWidgetId, snapshot);
        }
    }

    private static void Render(
        Context context,
        AppWidgetManager manager,
        int appWidgetId,
        FavouritesWidgetSnapshot snapshot)
    {
        if (snapshot.IsSignedOut || snapshot.Cells.Count == 0)
        {
            manager.UpdateAppWidget(appWidgetId, BuildEmptyViews(context, snapshot));
            return;
        }

        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_favourites);

        views.SetTextViewText(Resource.Id.widget_favourites_updated, snapshot.UpdatedLine);
        views.SetInt(
            Resource.Id.widget_favourites_updated,
            "setTextColor",
            Colour(context, Resource.Color.reeve_mut));

        var adapterIntent = new Intent(context, typeof(ReeveFavouritesWidgetService));
        adapterIntent.PutExtra(AppWidgetManager.ExtraAppwidgetId, appWidgetId);
        adapterIntent.SetData(global::Android.Net.Uri.Parse($"reeve-favourites://widget/{appWidgetId}"));

#pragma warning disable CA1422
        views.SetRemoteAdapter(Resource.Id.widget_favourites_grid, adapterIntent);
#pragma warning restore CA1422

        views.SetEmptyView(Resource.Id.widget_favourites_grid, Resource.Id.widget_favourites_grid_empty);

        views.SetPendingIntentTemplate(Resource.Id.widget_favourites_grid, DeepLinkTemplate(context));

        manager.UpdateAppWidget(appWidgetId, views);

#pragma warning disable CA1422
        manager.NotifyAppWidgetViewDataChanged(appWidgetId, Resource.Id.widget_favourites_grid);
#pragma warning restore CA1422
    }

    private static RemoteViews BuildEmptyViews(Context context, FavouritesWidgetSnapshot snapshot)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_favourites_empty);

        var title = snapshot.IsSignedOut
            ? FavouritesWidgetSnapshot.SignedOutMessage
            : snapshot.EmptyMessage ?? FavouritesWidgetSnapshot.NoFavouritesMessage;
        views.SetTextViewText(Resource.Id.widget_favourites_empty_title, title);

        views.SetViewVisibility(
            Resource.Id.widget_favourites_empty_body,
            snapshot.IsSignedOut ? ViewStates.Gone : ViewStates.Visible);

        views.SetInt(
            Resource.Id.widget_favourites_empty_icon,
            "setColorFilter",
            Colour(context, Resource.Color.reeve_mut));

        views.SetOnClickPendingIntent(Resource.Id.widget_favourites_empty_root, DeepLinkTemplate(context));

        return views;
    }

    private static PendingIntent? DeepLinkTemplate(Context context)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(Intent.ActionView);

        intent.AddFlags(ActivityFlags.SingleTop);

        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            flags |= PendingIntentFlags.Mutable;
        }

        return PendingIntent.GetActivity(context, TemplateRequestCode, intent, flags);
    }

    internal static int Colour(Context context, int colourResourceId) =>
        ContextCompat.GetColor(context, colourResourceId);

    internal static void Log(string message) =>
        System.Diagnostics.Debug.WriteLine($"ReeveFavouritesWidgetProvider: {message}");
}

internal static class FavouritesWidgetSnapshotSource
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static readonly TimeSpan ViewModeReadMaxAge = TimeSpan.FromSeconds(10);

    private static readonly object CacheGate = new();

    private static int sessionEpoch;

    private static volatile FavouritesWidgetSnapshot? current;
    private static DateTimeOffset capturedAtUtc = DateTimeOffset.MinValue;
    private static int refreshInFlight;

    internal static async Task<FavouritesWidgetSnapshot> GetAsync(
        bool forceRefresh,
        CancellationToken cancellationToken = default)
    {
        if (!forceRefresh && current is FavouritesWidgetSnapshot cached)
        {
            return cached;
        }

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var epoch = CurrentEpoch();

                FavouritesWidgetSnapshot built;
                try
                {
                    built = await BuildAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ReeveFavouritesWidgetProvider.Log($"snapshot build failed — {ex.GetType().Name}: {ex.Message}");

                    built = IsAuthenticated() ? current ?? Nothing() : FavouritesWidgetSnapshot.SignedOut();
                }

                if (!built.IsSignedOut && !MayPublish(epoch))
                {
                    ReeveFavouritesWidgetProvider.Log(
                        "the session moved while the snapshot was building — the cells are dropped, not cached.");

                    if (attempt >= 1 || !IsAuthenticated())
                    {
                        return FavouritesWidgetSnapshot.SignedOut();
                    }

                    continue;
                }

                lock (CacheGate)
                {
                    current = built;
                    capturedAtUtc = DateTimeOffset.UtcNow;
                }

                return built;
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    internal static FavouritesWidgetSnapshot GetForCollection()
    {
        FavouritesWidgetSnapshot? cached;
        DateTimeOffset cachedAtUtc;
        lock (CacheGate)
        {
            cached = current;
            cachedAtUtc = capturedAtUtc;
        }

        var decision = FavouritesWidgetCachePolicy.Decide(
            isAuthenticated: IsAuthenticated(),
            hasCache: cached is not null,
            cachedAtUtc,
            DateTimeOffset.UtcNow);

        switch (decision)
        {
            case FavouritesCacheDecision.Evict:
                Forget();

                RequestBackgroundRefresh();
                return FavouritesWidgetSnapshot.SignedOut();

            case FavouritesCacheDecision.ServeCache:
                return cached!;

            default:
                RequestBackgroundRefresh();

                return cached ?? Nothing();
        }
    }

    internal static void Forget()
    {
        lock (CacheGate)
        {
            current = null;
            capturedAtUtc = DateTimeOffset.MinValue;
            sessionEpoch++;
        }
    }

    private static int CurrentEpoch()
    {
        lock (CacheGate)
        {
            return sessionEpoch;
        }
    }

    private static bool MayPublish(int epoch)
    {
        if (!IsAuthenticated())
        {
            Forget();
            return false;
        }

        lock (CacheGate)
        {
            return epoch == sessionEpoch;
        }
    }

    internal static void ForgetIfSignedOut()
    {
        if (!IsAuthenticated())
        {
            Forget();
        }
    }

    private static bool IsAuthenticated() => Resolve<ISessionService>()?.IsAuthenticated == true;

    private static void RequestBackgroundRefresh()
    {
        if (Interlocked.CompareExchange(ref refreshInFlight, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ReeveFavouritesWidgetProvider.RefreshAllAsync().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref refreshInFlight, 0);
            }
        });
    }

    private static TimeZoneInfo LocalZone() =>
        (Resolve<TimeProvider>() ?? TimeProvider.System).LocalTimeZone;

    private static FavouritesWidgetSnapshot Nothing() => FavouritesWidgetSnapshot.Create(
        isAuthenticated: true,
        favourites: null,
        accessibleDevices: null,
        isFromOfflineCache: false,
        nowUtc: DateTimeOffset.UtcNow,
        localZone: LocalZone());

    private static async Task<FavouritesWidgetSnapshot> BuildAsync(CancellationToken cancellationToken)
    {
        var session = Resolve<ISessionService>();
        if (session is null)
        {
            ReeveFavouritesWidgetProvider.Log("no ISessionService registered — rendering the signed-out snapshot.");
            return FavouritesWidgetSnapshot.SignedOut();
        }

        if (!session.IsAuthenticated)
        {
            try
            {
                await session.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReeveFavouritesWidgetProvider.Log($"session initialise failed — {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (!session.IsAuthenticated)
        {
            return FavouritesWidgetSnapshot.SignedOut();
        }

        var favouritesService = Resolve<IFavouritesService>();
        var deviceList = Resolve<DeviceList>();

        var favourites = Array.Empty<Guid>() as IReadOnlyList<Guid>;
        if (favouritesService is null)
        {
            ReeveFavouritesWidgetProvider.Log("no IFavouritesService registered — rendering an empty grid.");
        }
        else
        {
            try
            {
                favourites = await favouritesService.GetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReeveFavouritesWidgetProvider.Log($"favourites read failed — {ex.GetType().Name}: {ex.Message}");
            }
        }

        var devices = Array.Empty<TypedDeviceSummaryResponse>() as IReadOnlyList<TypedDeviceSummaryResponse>;
        var isFromOfflineCache = false;
        DateTimeOffset? heldAsOf = null;

        if (deviceList is null)
        {
            ReeveFavouritesWidgetProvider.Log("no DeviceList registered — rendering an empty grid.");
        }
        else
        {
            try
            {
                var answered = await deviceList.GetAsync(cancellationToken).ConfigureAwait(false);
                var latest = deviceList.Current as DeviceListSnapshot.Answered ?? answered;
                devices = latest.Summaries();
                if (Resolve<IDeviceUpdatesClient>()?.UnbrokenStream is null)
                {
                    heldAsOf = latest.FetchedAt;
                }
            }
            catch (Exception ex)
            {
                ReeveFavouritesWidgetProvider.Log($"device fetch failed — {ex.GetType().Name}: {ex.Message}");
                devices = await ReadSavedDevicesAsync(deviceList, cancellationToken).ConfigureAwait(false);
                isFromOfflineCache = true;
            }
        }

        var viewModeService = Resolve<IViewModeService>();
        var viewMode = viewModeService is null
            ? ViewMode.Basic
            : await viewModeService.RefreshIfOlderThanAsync(ViewModeReadMaxAge, cancellationToken).ConfigureAwait(false);

        return FavouritesWidgetSnapshot.Create(
            isAuthenticated: session.IsAuthenticated,
            favourites,
            devices,
            isFromOfflineCache,
            heldAsOf ?? DateTimeOffset.UtcNow,
            localZone: LocalZone(),
            viewMode: viewMode);
    }

    private static async Task<IReadOnlyList<TypedDeviceSummaryResponse>> ReadSavedDevicesAsync(
        DeviceList deviceList,
        CancellationToken cancellationToken)
    {
        if (deviceList.Current is not DeviceListSnapshot.Empty)
        {
            return deviceList.Current.Summaries();
        }

        var saved = await LoadCachedDevicesAsync(cancellationToken).ConfigureAwait(false);
        deviceList.OfferSaved(saved);
        return saved;
    }

    private static async Task<IReadOnlyList<TypedDeviceSummaryResponse>> LoadCachedDevicesAsync(
        CancellationToken cancellationToken)
    {
        var cache = Resolve<IOfflineCacheStore>();
        if (cache is null)
        {
            return Array.Empty<TypedDeviceSummaryResponse>();
        }

        try
        {
            var dashboard = await cache.LoadDashboardAsync(cancellationToken).ConfigureAwait(false);
            return dashboard?.Devices.ToArray() ?? Array.Empty<TypedDeviceSummaryResponse>();
        }
        catch (Exception ex)
        {
            ReeveFavouritesWidgetProvider.Log($"offline cache read failed — {ex.GetType().Name}: {ex.Message}");
            return Array.Empty<TypedDeviceSummaryResponse>();
        }
    }

    private static T? Resolve<T>()
        where T : class
    {
        try
        {
            return ServiceProviderAccessor.Services?.GetService<T>();
        }
        catch (Exception ex)
        {
            ReeveFavouritesWidgetProvider.Log($"could not resolve {typeof(T).Name} — {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}
