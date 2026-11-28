using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.Views;
using AndroidX.Activity;
using AndroidX.Core.View;
using Microsoft.Maui.ApplicationModel;
using Reeve.Mobile.Infrastructure;

using View = global::Android.Views.View;

namespace Reeve.Mobile.Platforms.Android;

public sealed class AndroidImmersiveMode : IImmersiveMode
{
    public IDisposable Enter(Page page, Action onBack)
    {
        if (page.Handler?.PlatformView is not View view)
        {
            return Restore.None;
        }

        var activity = ActivityOf(view.Context) ?? Platform.CurrentActivity;
        var before = activity?.RequestedOrientation;
        if (activity is not null)
        {
            activity.RequestedOrientation = ScreenOrientation.FullSensor;
        }

        SystemUiFlags? flagsBefore = null;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var controller = Controller(view);
            if (controller is not null)
            {
                controller.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;
                controller.Hide(WindowInsetsCompat.Type.SystemBars());
            }
        }
        else
        {
            flagsBefore = view.SystemUiFlags;
            view.SystemUiFlags = flagsBefore.Value | LegacyImmersive;
        }

        return new Restore(view, activity, before, flagsBefore, InterceptBack(view, activity, onBack), DrawUnderCutout(view));
    }

    private static Action? DrawUnderCutout(View view)
    {
        var window = (ViewTreeOnBackPressedDispatcherOwner.Get(view) as Dialog)?.Window;
        if (window is null)
        {
            return null;
        }

        var background = window.DecorView.Background;
        window.SetBackgroundDrawable(new ColorDrawable(global::Android.Graphics.Color.Black));
        var attributes = window.Attributes;
        LayoutInDisplayCutoutMode? cutout = null;
        if (OperatingSystem.IsAndroidVersionAtLeast(28) && attributes is not null)
        {
            cutout = attributes.LayoutInDisplayCutoutMode;
            attributes.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.ShortEdges;
            window.Attributes = attributes;
        }

        return () =>
        {
            window.SetBackgroundDrawable(background);
            if (OperatingSystem.IsAndroidVersionAtLeast(28) && window.Attributes is { } current && cutout is { } mode)
            {
                current.LayoutInDisplayCutoutMode = mode;
                window.Attributes = current;
            }
        };
    }

    private static OnBackPressedCallback? InterceptBack(View view, Activity? activity, Action onBack)
    {
        var dispatcher = ViewTreeOnBackPressedDispatcherOwner.Get(view)?.OnBackPressedDispatcher
            ?? (activity as ComponentActivity)?.OnBackPressedDispatcher;
        if (dispatcher is null)
        {
            return null;
        }

        var callback = new BackCallback(onBack);
        dispatcher.AddCallback(callback);
        return callback;
    }

    private sealed class BackCallback(Action onBack) : OnBackPressedCallback(true)
    {
        public override void HandleOnBackPressed() => onBack();
    }

#pragma warning disable CA1422, CS0618
    private const SystemUiFlags LegacyImmersive = SystemUiFlags.ImmersiveSticky | SystemUiFlags.HideNavigation
        | SystemUiFlags.Fullscreen | SystemUiFlags.LayoutStable | SystemUiFlags.LayoutHideNavigation | SystemUiFlags.LayoutFullscreen;
#pragma warning restore CA1422, CS0618

#pragma warning disable CA1422, CS0618 // The view-based controller works on every API level; the window-based one needs the dialog's Window.
    private static WindowInsetsControllerCompat? Controller(View view) => ViewCompat.GetWindowInsetsController(view);
#pragma warning restore CA1422, CS0618

    private static Activity? ActivityOf(Context? context)
    {
        while (context is ContextWrapper wrapper)
        {
            if (wrapper is Activity activity)
            {
                return activity;
            }

            context = wrapper.BaseContext;
        }

        return context as Activity;
    }

    private sealed class Restore(View? view, Activity? activity, ScreenOrientation? before, SystemUiFlags? flagsBefore = null, OnBackPressedCallback? back = null, Action? undoWindow = null) : IDisposable
    {
        public static readonly IDisposable None = new Restore(null, null, null);

        private bool disposed;

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            back?.Remove();
            undoWindow?.Invoke();
            if (view is not null && flagsBefore is { } flags)
            {
#pragma warning disable CA1422, CS0618
                view.SystemUiFlags = flags;
#pragma warning restore CA1422, CS0618
            }
            else if (view is not null)
            {
                Controller(view)?.Show(WindowInsetsCompat.Type.SystemBars());
            }

            if (activity is not null && before is { } orientation)
            {
                activity.RequestedOrientation = orientation;
            }
        }
    }
}
