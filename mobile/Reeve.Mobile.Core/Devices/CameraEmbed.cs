using System.Globalization;
using System.Net;
using Reeve.Contracts;

namespace Reeve.Mobile.Core.Devices;

public static class CameraEmbed
{
    private const string EmbedPath = "/embed/camera/";

    public static string SetZoomableScript(bool on)
    {
        var flag = on ? "true" : "false";
        return $"window.reeveEmbedZoomable={flag};window.reeveEmbed?.setZoomable({flag})";
    }

    public const string ProbeScript =
        "(function(){try{var e=window.reeveEmbed;if(!e)return 'connecting';" +
        "if(typeof e.pictureState!=='function')return 'unsupported';" +
        "var s=e.pictureState();return s==='live'||s==='failed'?s:'connecting';}catch(x){return 'connecting';}})()";

    public static CameraProbe ParseProbe(string? answer) => answer?.Trim().Trim('"').ToLowerInvariant() switch
    {
        "live" or "unsupported" => CameraProbe.Live,
        "failed" => CameraProbe.Failed,
        _ => CameraProbe.Connecting,
    };

    public static string? BuildUrl(string? baseUrl, Guid deviceId)
    {
        return TryGetHttpBase(baseUrl, out var normalised, out _)
            ? normalised + EmbedPath + deviceId.ToString("D", CultureInfo.InvariantCulture)
            : null;
    }

    public static string? BuildSessionCookie(CookieContainer container, string? baseUrl)
    {
        ArgumentNullException.ThrowIfNull(container);

        if (!TryGetHttpBase(baseUrl, out _, out var baseUri))
        {
            return null;
        }

        Cookie? session = null;
        foreach (Cookie candidate in container.GetCookies(baseUri))
        {
            if (string.Equals(candidate.Name, SessionCookieDefaults.CookieName, StringComparison.Ordinal))
            {
                session = candidate;
                break;
            }
        }

        if (session is null || string.IsNullOrWhiteSpace(session.Value))
        {
            return null;
        }

        var cookie = $"{SessionCookieDefaults.CookieName}={session.Value}; Path=/; HttpOnly; SameSite=Lax";

        if (baseUri.Scheme == Uri.UriSchemeHttps)
        {
            cookie += "; Secure";
        }

        if (session.Expires != default)
        {
            cookie += "; Expires=" + session.Expires.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);
        }

        return cookie;
    }

    private static bool TryGetHttpBase(string? baseUrl, out string normalised, out Uri baseUri)
    {
        normalised = string.Empty;
        baseUri = null!;

        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        baseUri = parsed;
        normalised = baseUrl.Trim().TrimEnd('/');
        return true;
    }
}
