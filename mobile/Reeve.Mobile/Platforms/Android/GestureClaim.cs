using AView = global::Android.Views.View;

namespace Reeve.Mobile.Platforms.Android;

internal static class GestureClaim
{
    public static void Disallow(AView? view, bool disallow) => view?.Parent?.RequestDisallowInterceptTouchEvent(disallow);
}
