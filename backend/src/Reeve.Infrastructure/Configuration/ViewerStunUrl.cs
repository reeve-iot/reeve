using System.Text.RegularExpressions;

namespace Reeve.Infrastructure.Configuration;

internal static partial class ViewerStunUrl
{
    public static string[] Valid(Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSettings options) =>
        options.ViewerStunUrls.Where(value => !string.IsNullOrWhiteSpace(value)).Where(IsValid).ToArray();

    public static bool IsOn(Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSettings options) => options.IsConfigured && Valid(options).Length > 0;

    public static bool IsValid(string value)
    {
        var match = Shape().Match(value);
        return match.Success
            && (!match.Groups["port"].Success || int.Parse(match.Groups["port"].Value) is >= 1 and <= 65535);
    }

    [GeneratedRegex(@"^stun:(\[[0-9a-fA-F:.]+\]|[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?)(:(?<port>[0-9]{1,5}))?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}
