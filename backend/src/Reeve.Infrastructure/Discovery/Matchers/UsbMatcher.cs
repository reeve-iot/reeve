using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery.Matchers;

public static class UsbMatcher
{
    private const string CriteriaVendor = "vendor";
    private const string CriteriaProduct = "product";
    private const string CriteriaSerialPattern = "serialPattern";

    public static bool Matches(
        DiscoveredCandidate candidate,
        IReadOnlyDictionary<string, string> criteria,
        DiscoveryPatternMatcher? patterns = null,
        string? pluginTypeId = null)
    {
        if (!string.Equals(candidate.Type, "usb", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (criteria.TryGetValue(CriteriaVendor, out var vendor))
        {
            if (!candidate.Metadata.TryGetValue("vendor", out var actualVendor) ||
                !string.Equals(actualVendor?.ToString(), vendor, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (criteria.TryGetValue(CriteriaProduct, out var product))
        {
            if (!candidate.Metadata.TryGetValue("product", out var actualProduct) ||
                !string.Equals(actualProduct?.ToString(), product, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (criteria.TryGetValue(CriteriaSerialPattern, out var serialPattern))
        {
            if (!candidate.Metadata.TryGetValue("serial", out var serial) || serial == null)
            {
                return false;
            }

            if (!(patterns ?? DiscoveryPatternMatcher.Default).IsMatch(pluginTypeId, CriteriaSerialPattern, serial.ToString()!, serialPattern))
            {
                return false;
            }
        }

        return true;
    }
}
