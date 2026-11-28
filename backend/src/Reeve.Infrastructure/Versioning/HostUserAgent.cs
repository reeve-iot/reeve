namespace Reeve.Infrastructure.Versioning;

public static class HostUserAgent
{
    public static string Value { get; } = Build(new AppVersionProvider().InformationalVersion);

    public static string Build(string informationalVersion)
    {
        var plus = informationalVersion.IndexOf('+', StringComparison.Ordinal);
        var version = plus >= 0 ? informationalVersion[..plus] : informationalVersion;
        return $"Reeve/{version}";
    }
}
