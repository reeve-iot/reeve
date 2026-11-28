using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Mobile.Core;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Infrastructure;

using AndroidUri = global::Android.Net.Uri;

namespace Reeve.Mobile.Platforms.Android;

[BroadcastReceiver(
    Name = "dev.reeve_iot.mobile.ReevePresenceWidgetProvider",
    Label = "Reeve · Who's home",
    Exported = true)]
[IntentFilter(new[] { "android.appwidget.action.APPWIDGET_UPDATE" })]
[MetaData("android.appwidget.provider", Resource = "@xml/widget_presence_info")]
public sealed class ReevePresenceWidgetProvider : AppWidgetProvider
{
    private const int MaxConcurrentLocationReads = 4;

    private static readonly TimeSpan GoAsyncBuildDeadline = TimeSpan.FromSeconds(8);

    private static readonly object CacheGate = new();

    private static int sessionEpoch;

    private static int refreshInFlight;

    private static int refreshPending;

    private static readonly Dictionary<Guid, UserLocationResponse> lastKnownByUser = [];

    private static (GeoPoint Point, double RadiusMetres)? lastKnownHome;

    private static volatile PresenceWidgetSnapshot? latestSnapshot;

    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        if (context is null || appWidgetIds is null || appWidgetIds.Length == 0)
        {
            return;
        }

        var applicationContext = context.ApplicationContext ?? context;
        var ids = (int[])appWidgetIds.Clone();

        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                await RenderAsync(applicationContext, ids).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"presence widget update failed — {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try
                {
                    pending?.Finish();
                }
                catch (Exception ex)
                {
                    Log($"could not finish the broadcast — {ex.GetType().Name}: {ex.Message}");
                }
            }
        });
    }

    public override void OnDisabled(Context? context)
    {
        Forget();
        base.OnDisabled(context);
    }

    internal static async Task RefreshAllAsync(Context context)
    {
        try
        {
            var manager = AppWidgetManager.GetInstance(context);
            var ids = manager?.GetAppWidgetIds(
                new ComponentName(context, Java.Lang.Class.FromType(typeof(ReevePresenceWidgetProvider))));
            if (ids is null || ids.Length == 0)
            {
                return;
            }

            await RenderAsync(context, ids).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"presence widget refresh failed — {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static IReadOnlyList<PresenceWidgetPerson> RowsForAdapter(Context context)
    {
        var session = Resolve<ISessionService>();
        if (session is null || !session.IsAuthenticated)
        {
            ForgetIfResident();

            RequestBackgroundRefresh(context);
            return [];
        }

        var snapshot = latestSnapshot;
        if (snapshot is null)
        {
            RequestBackgroundRefresh(context);
            return [];
        }

        return snapshot.IsSignedOut
            ? []
            : snapshot.People.Where(person => !person.IsSignInPrompt).ToArray();
    }

    internal static RemoteViews BuildRowViews(Context context, PresenceWidgetPerson person)
    {
        var row = new RemoteViews(context.PackageName, Resource.Layout.widget_presence_row);

        SetTextOrHide(row, Resource.Id.widget_presence_row_name, person.Name);
        SetTextOrHide(row, Resource.Id.widget_presence_row_seen, person.StatusLine);
        SetTextOrHide(row, Resource.Id.widget_presence_row_state, person.StateWord);

        row.SetImageViewResource(Resource.Id.widget_presence_row_avatar, Resource.Drawable.ic_person);

        row.SetInt(
            Resource.Id.widget_presence_row_avatar,
            "setColorFilter",
            ContextCompat.GetColor(context, person.IsStale ? Resource.Color.reeve_mut : Resource.Color.reeve_txt));

        row.SetInt(
            Resource.Id.widget_presence_row_state,
            "setTextColor",
            ContextCompat.GetColor(context, Resource.Color.reeve_mut));

        row.SetOnClickFillInIntent(Resource.Id.widget_presence_row_root, new Intent());

        return row;
    }

    private static async Task RenderAsync(Context context, int[] appWidgetIds)
    {
        var epoch = CurrentEpoch();

        var snapshot = await BuildSnapshotAsync(context).ConfigureAwait(false);
        if (snapshot is null)
        {
            return;
        }

        if (!snapshot.IsSignedOut && !MayPublish(epoch))
        {
            Log("session ended while the snapshot was building — the frame is dropped, not painted.");
            return;
        }

        latestSnapshot = snapshot;

        var manager = AppWidgetManager.GetInstance(context);
        if (manager is null)
        {
            return;
        }

        foreach (var appWidgetId in appWidgetIds)
        {
            manager.UpdateAppWidget(appWidgetId, BuildRootViews(context, snapshot, appWidgetId));

            if (snapshot.IsSignedOut)
            {
                continue;
            }

#pragma warning disable CA1422 // Deprecated at API 35 alongside SetRemoteAdapter(int, Intent); the replacement
            manager.NotifyAppWidgetViewDataChanged(appWidgetId, Resource.Id.widget_presence_list);
#pragma warning restore CA1422
        }
    }

    private static async Task<PresenceWidgetSnapshot?> BuildSnapshotAsync(Context context)
    {
        var epoch = CurrentEpoch();

        var session = Resolve<ISessionService>();
        if (session is null)
        {
            Forget();
            Log("no ISessionService registered — caches dropped, leaving the previous frame in place.");
            return null;
        }

        using var deadline = new CancellationTokenSource(GoAsyncBuildDeadline);
        var cancellationToken = deadline.Token;

        if (!session.IsAuthenticated)
        {
            try
            {
                await session.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"session initialise failed — {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (!session.IsAuthenticated)
        {
            Forget();
            return PresenceWidgetSnapshot.SignedOut();
        }

        var apiClient = Resolve<IReeveApiClient>();
        if (apiClient is null)
        {
            Log("no IReeveApiClient registered — leaving the previous frame in place.");
            return null;
        }

        GeoPoint? home = null;
        var radiusMetres = 0.0;
        var homeFromCache = false;
        try
        {
            var response = await apiClient.GetHomeAsync(cancellationToken).ConfigureAwait(false);
            home = response.Latitude is { } latitude && response.Longitude is { } longitude
                ? new GeoPoint(latitude, longitude)
                : null;
            radiusMetres = response.RadiusMeters;

            if (MayPublish(epoch))
            {
                lock (CacheGate)
                {
                    lastKnownHome = home is null ? null : (home, radiusMetres);
                }
            }
        }
        catch (Exception ex)
        {
            lock (CacheGate)
            {
                if (lastKnownHome is { } cached)
                {
                    home = cached.Point;
                    radiusMetres = cached.RadiusMetres;
                    homeFromCache = true;
                }
            }

            Log($"home unreachable ({(homeFromCache ? "using last known" : "none cached")}) — "
                + $"{ex.GetType().Name}: {ex.Message}");
        }

        var self = session.CurrentUser;

        var members = await PresenceHouseholdSource.LoadAsync(apiClient, self?.Permissions, Log, cancellationToken)
            .ConfigureAwait(false);

        var readings = new List<WidgetPresenceReading>();

        if (members is not null)
        {
            using var gate = new SemaphoreSlim(MaxConcurrentLocationReads);
            var reads = members.Select(async member =>
            {
                await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    return await ReadAsync(
                        member.UserId,
                        member.Name,
                        epoch,
                        member.FetchLatest)
                        .ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            readings.AddRange(await Task.WhenAll(reads).ConfigureAwait(false));
        }
        else if (self is not null)
        {
            readings.Add(await ReadAsync(
                self.Id,
                self.DisplayName,
                epoch,
                () => apiClient.GetMyLatestLocationAsync(null, null, cancellationToken)).ConfigureAwait(false));
        }

        return PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: members is not null,
            selfUserId: self?.Id ?? Guid.Empty,
            readings: readings,
            home: home,
            homeRadiusMetres: radiusMetres,
            nowUtc: DateTimeOffset.UtcNow,
            localZone: (Resolve<TimeProvider>() ?? TimeProvider.System).LocalTimeZone);
    }

    private static async Task<WidgetPresenceReading> ReadAsync(
        Guid userId,
        string displayName,
        int epoch,
        Func<Task<UserLocationResponse>> fetch)
    {
        UserLocationResponse? location;
        var isFromCache = false;

        try
        {
            location = await fetch().ConfigureAwait(false);

            if (MayPublish(epoch))
            {
                lock (CacheGate)
                {
                    lastKnownByUser[userId] = location;
                }
            }
        }
        catch
        {
            lock (CacheGate)
            {
                location = lastKnownByUser.TryGetValue(userId, out var previous) ? previous : null;
            }

            isFromCache = true;
        }

        return location is null
            ? new WidgetPresenceReading(userId, displayName, null, null)
            : new WidgetPresenceReading(
                userId,
                displayName,
                new GeoPoint(location.Latitude, location.Longitude),
                location.RecordedAtUtc,
                isFromCache);
    }

    private static RemoteViews BuildRootViews(Context context, PresenceWidgetSnapshot snapshot, int appWidgetId)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_presence);

        views.SetTextViewText(Resource.Id.widget_presence_updated, snapshot.UpdatedLine ?? string.Empty);
        views.SetViewVisibility(
            Resource.Id.widget_presence_updated,
            string.IsNullOrWhiteSpace(snapshot.UpdatedLine) ? ViewStates.Gone : ViewStates.Visible);

        var openApp = OpenAppPendingIntent(context);
        views.SetOnClickPendingIntent(Resource.Id.widget_presence_title, openApp);
        views.SetOnClickPendingIntent(Resource.Id.widget_presence_updated, openApp);
        views.SetOnClickPendingIntent(Resource.Id.widget_presence_list_empty, openApp);

        if (snapshot.IsSignedOut)
        {
            views.SetViewVisibility(Resource.Id.widget_presence_list, ViewStates.Gone);
            views.SetTextViewText(
                Resource.Id.widget_presence_list_empty, FavouritesWidgetSnapshot.SignedOutMessage);
            views.SetViewVisibility(Resource.Id.widget_presence_list_empty, ViewStates.Visible);
            return views;
        }

        BindRowAdapter(views, context, appWidgetId);
        views.SetViewVisibility(
            Resource.Id.widget_presence_list,
            snapshot.People.Count > 0 ? ViewStates.Visible : ViewStates.Gone);

        var note = string.Join(
            "\n\n",
            new[] { snapshot.EmptyMessage, snapshot.NoteLine }.Where(line => !string.IsNullOrWhiteSpace(line)));

        views.SetTextViewText(Resource.Id.widget_presence_list_empty, note);
        views.SetViewVisibility(
            Resource.Id.widget_presence_list_empty,
            string.IsNullOrEmpty(note) ? ViewStates.Gone : ViewStates.Visible);

        return views;
    }

    private static void BindRowAdapter(RemoteViews views, Context context, int appWidgetId)
    {
        var adapterIntent = new Intent(context, typeof(ReevePresenceWidgetService));
        adapterIntent.PutExtra(AppWidgetManager.ExtraAppwidgetId, appWidgetId);

        adapterIntent.SetData(AndroidUri.Parse($"reeve-presence://widget/{appWidgetId}"));

#pragma warning disable CA1422 // SetRemoteAdapter(int, Intent) is deprecated at API 31 in favour of the
        views.SetRemoteAdapter(Resource.Id.widget_presence_list, adapterIntent);
#pragma warning restore CA1422

        views.SetPendingIntentTemplate(Resource.Id.widget_presence_list, OpenAppPendingIntent(context));
    }

    private static PendingIntent? OpenAppPendingIntent(Context context)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(Intent.ActionMain);
        intent.AddCategory(Intent.CategoryLauncher);

        intent.AddFlags(ActivityFlags.SingleTop);

        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            flags |= PendingIntentFlags.Mutable;
        }

        return PendingIntent.GetActivity(context, 0, intent, flags);
    }

    private static void SetTextOrHide(RemoteViews row, int viewId, string? text)
    {
        var value = text ?? string.Empty;
        row.SetTextViewText(viewId, value);
        row.SetViewVisibility(viewId, value.Length == 0 ? ViewStates.Gone : ViewStates.Visible);
    }

    private static void Forget()
    {
        latestSnapshot = null;
        lock (CacheGate)
        {
            lastKnownByUser.Clear();
            lastKnownHome = null;
            sessionEpoch++;
        }
    }

    private static void ForgetIfResident()
    {
        var hadSnapshot = latestSnapshot is not null;
        latestSnapshot = null;

        lock (CacheGate)
        {
            if (!hadSnapshot && lastKnownByUser.Count == 0 && lastKnownHome is null)
            {
                return;
            }

            lastKnownByUser.Clear();
            lastKnownHome = null;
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
        if (Resolve<ISessionService>()?.IsAuthenticated != true)
        {
            Forget();
            return false;
        }

        lock (CacheGate)
        {
            return epoch == sessionEpoch;
        }
    }

    private static void RequestBackgroundRefresh(Context context)
    {
        Interlocked.Exchange(ref refreshPending, 1);

        if (Interlocked.CompareExchange(ref refreshInFlight, 1, 0) != 0)
        {
            return;
        }

        Drain();

        void Drain()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    for (var lap = 0; lap < 2; lap++)
                    {
                        Interlocked.Exchange(ref refreshPending, 0);

                        await RefreshAllAsync(context).ConfigureAwait(false);

                        if (Volatile.Read(ref refreshPending) == 0)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref refreshInFlight, 0);

                    if (Volatile.Read(ref refreshPending) != 0
                        && Interlocked.CompareExchange(ref refreshInFlight, 1, 0) == 0)
                    {
                        Drain();
                    }
                }
            });
        }
    }

    internal static void ForgetIfSignedOut()
    {
        if (Resolve<ISessionService>()?.IsAuthenticated != true)
        {
            Forget();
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
            Log($"could not resolve {typeof(T).Name} — {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void Log(string message) =>
        System.Diagnostics.Debug.WriteLine($"ReevePresenceWidgetProvider: {message}");
}

[Service(
    Name = "dev.reeve_iot.mobile.ReevePresenceWidgetService",
    Permission = "android.permission.BIND_REMOTEVIEWS",
    Exported = false)]
public sealed class ReevePresenceWidgetService : RemoteViewsService
{
    public override IRemoteViewsFactory OnGetViewFactory(Intent? intent) =>
        new PresenceRowFactory(ApplicationContext ?? global::Android.App.Application.Context);
}

internal sealed class PresenceRowFactory : Java.Lang.Object, RemoteViewsService.IRemoteViewsFactory
{
    private readonly Context context;
    private IReadOnlyList<PresenceWidgetPerson> rows = [];

    internal PresenceRowFactory(Context context) => this.context = context;

    public int Count => rows.Count;

    public bool HasStableIds => false;

    public int ViewTypeCount => 1;

    public RemoteViews? LoadingView => null;

    public long GetItemId(int position) => position;

    public RemoteViews? GetViewAt(int position) =>
        position >= 0 && position < rows.Count
            ? ReevePresenceWidgetProvider.BuildRowViews(context, rows[position])
            : null;

    public void OnCreate()
    {
    }

    public void OnDataSetChanged() => rows = ReevePresenceWidgetProvider.RowsForAdapter(context);

    public void OnDestroy() => rows = [];
}
