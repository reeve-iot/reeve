namespace Reeve.Mobile.Core.Devices;

public enum MapNavigationDecision
{
    Allow,
    OpenExternally,
    Block,
}

public static class MapWebBridge
{
    public const string LocalPageUrl = "file:///android_asset/map/index.html";

    private const string LocalPagePath = "/android_asset/map/";

    public const string CallbackScheme = "reeve-map";

    private const string PersonHost = "person";

    public static string BuildSetFrameScript(MapFrame frame)
        => $"setFrameB64('{MapFrame.EncodeForBridge(frame)}')";

    public static string BuildSetThemeScript(bool isDark)
        => $"setTheme('{(isDark ? "dark" : "light")}')";

    public static bool TryReadDeviceTap(string? url, out string deviceId)
    {
        deviceId = string.Empty;

        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, CallbackScheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, PersonHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segment = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
        if (string.IsNullOrWhiteSpace(segment))
        {
            return false;
        }

        deviceId = segment;
        return true;
    }

    public static MapNavigationDecision DecideNavigation(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return MapNavigationDecision.Block;
        }

        if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        {
            return MapNavigationDecision.OpenExternally;
        }

        return uri.Scheme == Uri.UriSchemeFile
            && uri.AbsolutePath.StartsWith(LocalPagePath, StringComparison.Ordinal)
            ? MapNavigationDecision.Allow
            : MapNavigationDecision.Block;
    }

    public static bool IsLocalPage(string? url) => DecideNavigation(url) == MapNavigationDecision.Allow;
}
