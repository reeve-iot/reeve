using Android.Content;
using Android.Service.QuickSettings;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Platforms.Android;

public sealed class ReeveQuickSettingsTileRefresher : IQuickSettingsTileRefresher
{
    private readonly Context context;
    private readonly Action<string> log;

    public ReeveQuickSettingsTileRefresher(Context? context = null, Action<string>? log = null)
    {
        this.context = context ?? global::Android.App.Application.Context;
        this.log = log ?? (message => System.Diagnostics.Debug.WriteLine(message));
    }

    public Task RequestRelabelAsync()
    {
        foreach (var tileServiceType in ReeveSceneTileServiceBase.TileServiceTypes)
        {
            try
            {
                TileService.RequestListeningState(
                    context, new ComponentName(context, Java.Lang.Class.FromType(tileServiceType)));
            }
            catch (Exception ex)
            {
                log($"ReeveQuickSettingsTileRefresher: could not ask {tileServiceType.Name} to relabel — "
                    + $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        return Task.CompletedTask;
    }
}
