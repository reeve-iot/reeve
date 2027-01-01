using Android.App;
using Android.Content;
using Android.Views;
using Android.Widget;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Platforms.Android;

[Service(Name = "dev.reeve_iot.mobile.ReeveFavouritesWidgetService",
         Permission = "android.permission.BIND_REMOTEVIEWS",
         Exported = false)]
public sealed class ReeveFavouritesWidgetService : RemoteViewsService
{
    public override IRemoteViewsFactory OnGetViewFactory(Intent? intent) =>
        new FavouritesRemoteViewsFactory(ApplicationContext ?? global::Android.App.Application.Context);
}

internal sealed class FavouritesRemoteViewsFactory : Java.Lang.Object, RemoteViewsService.IRemoteViewsFactory
{
    private const float RuleWeightSum = 1000f;

    private readonly Context context;
    private IReadOnlyList<FavouritesWidgetCell> cells = Array.Empty<FavouritesWidgetCell>();

    internal FavouritesRemoteViewsFactory(Context context) => this.context = context;

    public int Count => cells.Count;

    public bool HasStableIds => false;

    public RemoteViews? LoadingView => null;

    public int ViewTypeCount => 1;

    public long GetItemId(int position) => position;

    public void OnCreate()
    {
    }

    public void OnDataSetChanged() => cells = ReeveFavouritesWidgetProvider.SnapshotForCollection().Cells;

    public void OnDestroy() => cells = Array.Empty<FavouritesWidgetCell>();

    public RemoteViews GetViewAt(int position)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_favourites_cell);

        var snapshot = cells;
        if (position < 0 || position >= snapshot.Count)
        {
            return views;
        }

        var cell = snapshot[position];

        views.SetImageViewResource(Resource.Id.widget_favourites_cell_icon, DrawableFor(cell.IconToken));

        views.SetInt(
            Resource.Id.widget_favourites_cell_icon,
            "setColorFilter",
            Colour(IconColourFor(cell)));

        views.SetTextViewText(Resource.Id.widget_favourites_cell_name, cell.Name);
        views.SetTextViewText(Resource.Id.widget_favourites_cell_status, cell.StatusLine);

        views.SetInt(
            Resource.Id.widget_favourites_cell_status,
            "setTextColor",
            Colour(Resource.Color.reeve_mut));

        ApplyRuleFill(views, cell);
        ApplyDeepLink(views, cell);

        return views;
    }

    private void ApplyRuleFill(RemoteViews views, FavouritesWidgetCell cell)
    {
        var trackColour = Colour(Resource.Color.reeve_line);
        var fillColour = cell.FillTone switch
        {
            WidgetFillTone.Live => Colour(Resource.Color.reeve_live),
            WidgetFillTone.Ok => Colour(Resource.Color.reeve_ok),
            WidgetFillTone.Err => Colour(Resource.Color.reeve_fault),
            WidgetFillTone.Info => Colour(Resource.Color.reeve_info),
            WidgetFillTone.Neutral => Colour(Resource.Color.reeve_mut),
            WidgetFillTone.Stale => Colour(Resource.Color.reeve_mut),
            _ => trackColour,
        };

        var fill = Math.Clamp(cell.Fill01, 0d, 1d);

        views.SetInt(Resource.Id.widget_favourites_cell_rule, "setBackgroundColor", fillColour);
        views.SetInt(Resource.Id.widget_favourites_cell_rule_rest, "setBackgroundColor", trackColour);

        views.SetInt(Resource.Id.widget_favourites_cell_rule, "setGravity", (int)GravityFlags.End);

        if (fill >= 1d)
        {
            views.SetViewVisibility(Resource.Id.widget_favourites_cell_rule_rest, ViewStates.Gone);
            views.SetFloat(Resource.Id.widget_favourites_cell_rule, "setWeightSum", RuleWeightSum);
            return;
        }

        views.SetViewVisibility(Resource.Id.widget_favourites_cell_rule_rest, ViewStates.Visible);

        views.SetFloat(
            Resource.Id.widget_favourites_cell_rule,
            "setWeightSum",
            (float)(RuleWeightSum / (1d - fill)));
    }

    private void ApplyDeepLink(RemoteViews views, FavouritesWidgetCell cell)
    {
        var fillIn = new Intent();

        if (DeviceControlGangs.TryParseControlId(cell.TargetId ?? string.Empty, out var deviceId, out var channelIndex)
            && deviceId != Guid.Empty)
        {
            fillIn.PutExtra(DeviceDeepLinkKeys.DeviceId, deviceId.ToString());
            if (channelIndex is int index)
            {
                fillIn.PutExtra(DeviceDeepLinkKeys.ChannelIndex, index);
            }
        }

        views.SetOnClickFillInIntent(Resource.Id.widget_favourites_cell_root, fillIn);
    }

    private static int DrawableFor(string? iconToken) => iconToken switch
    {
        WidgetIconTokens.Outlet => Resource.Drawable.ic_outlet,
        WidgetIconTokens.Sensor => Resource.Drawable.ic_sensor,
        WidgetIconTokens.Lock => Resource.Drawable.ic_lock,
        WidgetIconTokens.Person => Resource.Drawable.ic_person,
        _ => Resource.Drawable.ic_light,
    };

    private static int IconColourFor(FavouritesWidgetCell cell) => cell.IsStale
        ? Resource.Color.reeve_mut
        : cell.Tone switch
        {
            TileTone.Warn => Resource.Color.reeve_live,
            TileTone.Ok => Resource.Color.reeve_ok,
            TileTone.Err => Resource.Color.reeve_fault,
            TileTone.Info => Resource.Color.reeve_info,
            _ => Resource.Color.reeve_mut,
        };

    private int Colour(int colourResourceId) =>
        ReeveFavouritesWidgetProvider.Colour(context, colourResourceId);
}
