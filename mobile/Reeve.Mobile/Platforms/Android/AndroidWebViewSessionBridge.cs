using Android.Webkit;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Platforms.Android;

public sealed class AndroidWebViewSessionBridge(ICookieSessionStore cookieSessionStore) : IWebViewSessionBridge
{
    private readonly ICookieSessionStore cookieSessionStore = cookieSessionStore;

    public void Prepare(string? baseUrl)
    {
        var cookie = CameraEmbed.BuildSessionCookie(cookieSessionStore.Container, baseUrl);
        if (cookie is null || baseUrl is null)
        {
            return;
        }

        var manager = CookieManager.Instance;
        if (manager is null)
        {
            return;
        }

        manager.SetAcceptCookie(true);
        manager.SetCookie(baseUrl, cookie);
        manager.Flush();
    }

    public void Clear(string? baseUrl)
    {
        if (baseUrl is null)
        {
            return;
        }

        var manager = CookieManager.Instance;
        if (manager is null)
        {
            return;
        }

        manager.SetCookie(baseUrl, $"{Reeve.Contracts.SessionCookieDefaults.CookieName}=; Path=/; Max-Age=0");
        manager.Flush();
    }
}
