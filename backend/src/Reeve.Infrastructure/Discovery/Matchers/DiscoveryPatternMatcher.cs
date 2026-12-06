using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.Infrastructure.Discovery.Matchers;

public sealed class DiscoveryPatternMatcher(TimeSpan timeout, ILogger logger)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(250);

    public static DiscoveryPatternMatcher Default { get; } = new(DefaultTimeout, NullLogger.Instance);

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

    public bool IsMatch(string? pluginTypeId, string criterion, string input, string pattern)
    {
        try
        {
            return Regex.IsMatch(input, pattern, RegexOptions.IgnoreCase, timeout);
        }
        catch (RegexMatchTimeoutException)
        {
            logger.LogWarning(
                "Discovery criterion '{Criterion}' of plugin '{PluginTypeId}' with pattern '{Pattern}' timed out after {TimeoutMs} ms and counts as no match.",
                criterion, pluginTypeId ?? "unknown", pattern, timeout.TotalMilliseconds);
            return false;
        }
        catch (ArgumentException)
        {
            logger.LogWarning(
                "Discovery criterion '{Criterion}' of plugin '{PluginTypeId}' has an invalid pattern '{Pattern}' and counts as no match.",
                criterion, pluginTypeId ?? "unknown", pattern);
            return false;
        }
    }
}
