using Android.Content;
using Android.Content.PM;
using Android.Views;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using Reeve.Mobile.Controls;

using AViewGroup = global::Android.Views.ViewGroup;
using AWebView = global::Android.Webkit.WebView;

namespace Reeve.Mobile.Platforms.Android;

internal sealed class ClaimingWebViewHandler : WebViewHandler
{
    protected override AWebView CreatePlatformView()
    {
        var platformView = new ClaimingMauiWebView(this, Context)
        {
            LayoutParameters = new AViewGroup.LayoutParams(AViewGroup.LayoutParams.MatchParent, AViewGroup.LayoutParams.MatchParent),
        };

        platformView.Settings.JavaScriptEnabled = true;
        platformView.Settings.DomStorageEnabled = true;
        platformView.Settings.SetSupportMultipleWindows(true);

        if (Context.ApplicationInfo?.Flags.HasFlag(ApplicationInfoFlags.HardwareAccelerated) == false)
        {
            platformView.SetLayerType(LayerType.Software, null);
        }

        platformView.SetWebViewClient(new MauiWebViewClient(this));
        platformView.SetWebChromeClient(new MauiWebChromeClient(this));

        return platformView;
    }
}

internal sealed class ClaimingMauiWebView : MauiWebView
{
    private readonly ClaimingWebViewHandler owner;

    public ClaimingMauiWebView(ClaimingWebViewHandler handler, Context context)
        : base(handler, context)
    {
        owner = handler;
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        var handled = base.OnTouchEvent(e);

        if (owner.VirtualView is ClaimingWebView { ClaimWhile: { } claims }
            && claims()
            && e is { ActionMasked: not (MotionEventActions.Up or MotionEventActions.Cancel) })
        {
            GestureClaim.Disallow(this, true);
        }

        return handled;
    }
}
