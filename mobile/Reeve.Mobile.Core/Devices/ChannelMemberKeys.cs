using System.Text.RegularExpressions;

namespace Reeve.Mobile.Core.Devices;

public static partial class ChannelMemberKeys
{
    public const string IsOn = "isOn";

    public const string Brightness = "brightness";

    public const string CurrentTemperature = "currentTemperature";

    [GeneratedRegex(@"\[\d+\]\.(?<member>[A-Za-z0-9]+)$")]
    private static partial Regex ChannelKey { get; }

    public static bool IsChannelKey(string key) => ChannelKey.IsMatch(key);

    public static bool IsMember(string key) =>
        ChannelKey.Match(key) is { Success: true } match && match.Groups["member"].Value != IsOn;

    public static string? Sibling(string key, string member)
    {
        var match = ChannelKey.Match(key);
        return match.Success ? key[..match.Groups["member"].Index] + member : null;
    }

    public static string Key(string root, int number, string member) => $"{root}[{number}].{member}";
}
