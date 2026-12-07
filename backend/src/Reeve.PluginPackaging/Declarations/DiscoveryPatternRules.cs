using System.Text.RegularExpressions;

namespace Reeve.PluginPackaging.Declarations;

public static class DiscoveryPatternRules
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(250);

    public static string? PatternCriterionOf(string? matcherType) =>
        matcherType?.ToLowerInvariant() switch
        {
            "ble" => "namePattern",
            "dhcp" => "hostnamePattern",
            "ssdp" => "serverPattern",
            "usb" => "serialPattern",
            _ => null,
        };

    public static bool IsValidPattern(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.IgnoreCase, DefaultTimeout);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
