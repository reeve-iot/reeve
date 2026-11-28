using Android.App;
using Android.Content;
using Android.Service.QuickSettings;
using Android.Widget;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Infrastructure;

using AndroidTileState = Android.Service.QuickSettings.TileState;
using CoreTileState = Reeve.Mobile.Core.Android.TileState;

namespace Reeve.Mobile.Platforms.Android;

public abstract class ReeveSceneTileServiceBase : TileService
{
    public static readonly IReadOnlyList<Type> TileServiceTypes =
        [typeof(ReeveSceneTile1), typeof(ReeveSceneTile2), typeof(ReeveSceneTile3)];

    internal const string SettingsDeepLinkTarget = "quick-settings";

    internal const string Slot1Label = "Reeve scene 1";

    internal const string Slot2Label = "Reeve scene 2";

    internal const string Slot3Label = "Reeve scene 3";

    internal const string TileIconResource = "@drawable/ic_light";

    private QuickSettingsSceneSlots? slots;
    private IMainThreadDispatcher? dispatcher;
    private bool resolved;
    private bool subscribed;
    private bool isListening;

    protected abstract int Slot { get; }

    public override void OnStartListening()
    {
        base.OnStartListening();

        isListening = true;
        Subscribe();
        _ = RefreshAsync();
    }

    public override void OnStopListening()
    {
        isListening = false;
        Unsubscribe();

        Slots?.DisarmAll();

        base.OnStopListening();
    }

    public override void OnTileAdded()
    {
        base.OnTileAdded();

        RequestRelabel();
    }

    public override void OnClick()
    {
        base.OnClick();

        var current = Slots;
        if (current is null)
        {
            Log("no QuickSettingsSceneSlots — the tile cannot act.");
            return;
        }

        var dispatch = current.Confirm(Slot);
        if (dispatch is not null)
        {
            UnlockAndRun(new Java.Lang.Runnable(() => _ = DispatchAsync(dispatch)));
            return;
        }

        _ = ArmAsync(current);
    }

    public override void OnDestroy()
    {
        isListening = false;
        Unsubscribe();

        slots?.DisarmAll();

        base.OnDestroy();
    }

    private void RequestRelabel()
    {
        try
        {
            RequestListeningState(this, new ComponentName(this, Java.Lang.Class.FromType(GetType())));
        }
        catch (Exception ex)
        {
            Log($"could not request a listening state — {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task ArmAsync(QuickSettingsSceneSlots current)
    {
        SceneSlotArmOutcome outcome;
        try
        {
            outcome = await current.ArmAsync(Slot).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"could not arm slot {Slot} — {ex.GetType().Name}: {ex.Message}");
            outcome = SceneSlotArmOutcome.Refused;
        }

        if (outcome == SceneSlotArmOutcome.Refused)
        {
            Post(OpenSettings);
        }
    }

    private async Task DispatchAsync(Func<CancellationToken, Task<SceneActivationResult>> dispatch)
    {
        try
        {
            var result = await dispatch(CancellationToken.None).ConfigureAwait(false);
            Log($"slot {Slot} activated a scene: {result.DispatchedActionCount} action(s) dispatched, "
                + $"{result.SkippedActions.Count} skipped.");
        }
        catch (Exception ex) when (WriteOutcomeHandler.IsOutcome(ex))
        {
            Log($"slot {Slot} scene outcome was surfaced to the user: {ex.GetType().Name}");
        }
        catch (Exception ex)
        {
            Log($"slot {Slot} could not activate its scene — {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task RefreshAsync()
    {
        var current = Slots;
        if (current is null)
        {
            Log("no QuickSettingsSceneSlots — the tile cannot be labelled.");
            return;
        }

        try
        {
            var states = await current.GetSlotStatesAsync().ConfigureAwait(false);
            foreach (var state in states)
            {
                if (state.Slot == Slot)
                {
                    Paint(state.Label, ToAndroidState(state.TileState));
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"could not project slot {Slot} — {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnArmStateChanged(object? sender, SceneSlotArmChangedEventArgs e)
    {
        if (e.Slot != Slot)
        {
            return;
        }

        if (e.IsArmed)
        {
            Paint(QuickSettingsSceneSlots.ConfirmLabel, AndroidTileState.Active);
            return;
        }

        _ = RefreshAsync();
    }

    private static AndroidTileState ToAndroidState(CoreTileState state) => state switch
    {
        CoreTileState.Active => AndroidTileState.Active,
        CoreTileState.Inactive => AndroidTileState.Inactive,
        CoreTileState.Unavailable => AndroidTileState.Unavailable,
        _ => AndroidTileState.Unavailable,
    };

    private void Paint(string label, AndroidTileState state) => Post(() =>
    {
        if (!isListening)
        {
            return;
        }

        var tile = QsTile;
        if (tile is null)
        {
            return;
        }

        tile.Label = label;
        tile.State = state;
        tile.UpdateTile();
    });

    private void OpenSettings()
    {
        try
        {
            var intent = new Intent(this, typeof(MainActivity));
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            intent.PutExtra(DeviceDeepLinkKeys.SettingsTarget, SettingsDeepLinkTarget);

            if (OperatingSystem.IsAndroidVersionAtLeast(34))
            {
                var pending = PendingIntent.GetActivity(
                    this, Slot, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
                if (pending is null)
                {
                    Log($"slot {Slot} could not build a Settings PendingIntent.");
                    return;
                }

                StartActivityAndCollapse(pending);
            }
            else
            {
#pragma warning disable CA1422 // Obsoleted at API 34 — which is exactly why the branch above exists.
                StartActivityAndCollapse(intent);
#pragma warning restore CA1422
            }
        }
        catch (Exception ex)
        {
            Log($"could not open Settings from slot {Slot} — {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void Subscribe()
    {
        if (subscribed)
        {
            return;
        }

        var current = Slots;
        if (current is null)
        {
            return;
        }

        current.ArmStateChanged += OnArmStateChanged;
        current.WriteOutcomeNotice += ShowWriteOutcomeNotice;
        current.SlotStatesRefreshed += OnSlotStatesRefreshed;
        subscribed = true;
    }

    private void Unsubscribe()
    {
        if (!subscribed)
        {
            return;
        }

        subscribed = false;
        if (slots is not null)
        {
            slots.ArmStateChanged -= OnArmStateChanged;
            slots.WriteOutcomeNotice -= ShowWriteOutcomeNotice;
            slots.SlotStatesRefreshed -= OnSlotStatesRefreshed;
        }
    }

    private void Post(Action action)
    {
        var target = Dispatcher;
        if (target is null)
        {
            action();
            return;
        }

        target.Post(action);
    }

    private QuickSettingsSceneSlots? Slots
    {
        get
        {
            EnsureResolved();
            return slots;
        }
    }

    private void ShowWriteOutcomeNotice(string message) =>
        MainThread.BeginInvokeOnMainThread(() => Toast.MakeText(this, message, ToastLength.Long)?.Show());

    private void OnSlotStatesRefreshed(IReadOnlyList<SceneSlotState> states)
    {
        var state = states.FirstOrDefault(item => item.Slot == Slot);
        if (state is not null)
        {
            MainThread.BeginInvokeOnMainThread(() => Paint(state.Label, ToAndroidState(state.TileState)));
        }
    }

    private IMainThreadDispatcher? Dispatcher
    {
        get
        {
            EnsureResolved();
            return dispatcher;
        }
    }

    private void EnsureResolved()
    {
        if (resolved)
        {
            return;
        }

        resolved = true;
        slots = Resolve<QuickSettingsSceneSlots>();
        dispatcher = Resolve<IMainThreadDispatcher>();
    }

    private T? Resolve<T>()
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

    private void Log(string message) =>
        System.Diagnostics.Debug.WriteLine($"{GetType().Name}: {message}");
}

[Service(Name = "dev.reeve_iot.mobile.ReeveSceneTile1",
         Label = ReeveSceneTileServiceBase.Slot1Label,
         Icon = ReeveSceneTileServiceBase.TileIconResource,
         Permission = "android.permission.BIND_QUICK_SETTINGS_TILE",
         Exported = true)]
[IntentFilter(new[] { "android.service.quicksettings.action.QS_TILE" })]
public sealed class ReeveSceneTile1 : ReeveSceneTileServiceBase
{
    protected override int Slot => 1;
}

[Service(Name = "dev.reeve_iot.mobile.ReeveSceneTile2",
         Label = ReeveSceneTileServiceBase.Slot2Label,
         Icon = ReeveSceneTileServiceBase.TileIconResource,
         Permission = "android.permission.BIND_QUICK_SETTINGS_TILE",
         Exported = true)]
[IntentFilter(new[] { "android.service.quicksettings.action.QS_TILE" })]
public sealed class ReeveSceneTile2 : ReeveSceneTileServiceBase
{
    protected override int Slot => 2;
}

[Service(Name = "dev.reeve_iot.mobile.ReeveSceneTile3",
         Label = ReeveSceneTileServiceBase.Slot3Label,
         Icon = ReeveSceneTileServiceBase.TileIconResource,
         Permission = "android.permission.BIND_QUICK_SETTINGS_TILE",
         Exported = true)]
[IntentFilter(new[] { "android.service.quicksettings.action.QS_TILE" })]
public sealed class ReeveSceneTile3 : ReeveSceneTileServiceBase
{
    protected override int Slot => 3;
}
