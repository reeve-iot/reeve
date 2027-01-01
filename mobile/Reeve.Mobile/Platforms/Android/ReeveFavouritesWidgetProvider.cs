using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Platforms.Android;

[BroadcastReceiver(Name = ComponentClassName, Exported = true, Label = "Favourites")]
[IntentFilter(new[] { "android.appwidget.action.APPWIDGET_UPDATE" })]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_favourites_info")]
public sealed class ReeveFavouritesWidgetProvider : AppWidgetProvider, IWidgetUpdater
{
    internal const string ComponentClassName = "dev.reeve_iot.mobile.ReeveFavouritesWidgetProvider";

    private const int TemplateRequestCode = 0x8401;

    private static int refreshInFlight;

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
                await RenderAsync(applicationContext, appWidgetManager, appWidgetIds)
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
        Source()?.Forget();
        base.OnDisabled(context);
    }

    internal static FavouritesWidgetSnapshot SnapshotForCollection() =>
        Source()?.GetForCollection(RequestBackgroundRefresh) ?? FavouritesWidgetSnapshot.SignedOut();

    internal static void ForgetIfSignedOut() => Source()?.ForgetIfSignedOut();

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

            await RenderAsync(context, manager, ids).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"RefreshAllAsync failed — {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task RenderAsync(
        Context context,
        AppWidgetManager manager,
        int[] appWidgetIds)
    {
        var snapshot = Source() is { } source
            ? await source.BuildAsync().ConfigureAwait(false)
            : FavouritesWidgetSnapshot.SignedOut();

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
            title == FavouritesWidgetSnapshot.NoFavouritesMessage ? ViewStates.Visible : ViewStates.Gone);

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
                await RefreshAllAsync().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref refreshInFlight, 0);
            }
        });
    }

    private static FavouritesWidgetSource? Source()
    {
        try
        {
            return ServiceProviderAccessor.Services?.GetService<FavouritesWidgetSource>();
        }
        catch (Exception ex)
        {
            Log($"could not resolve the widget source — {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void Log(string message) =>
        System.Diagnostics.Debug.WriteLine($"ReeveFavouritesWidgetProvider: {message}");
}
