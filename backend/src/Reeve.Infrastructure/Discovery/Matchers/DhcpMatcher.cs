using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery.Matchers;

public sealed class DhcpMatcher
{
    private const string CriteriaVendorClassId = "vendorClassIdentifier";
    private const string CriteriaHostnamePattern = "hostnamePattern";
    private const string CriteriaParameterRequestListContains = "parameterRequestListContains";

    public static bool Matches(
        DiscoveredCandidate candidate,
        IReadOnlyDictionary<string, string> criteria,
        DiscoveryPatternMatcher? patterns = null,
        string? pluginTypeId = null)
    {
        if (!string.Equals(candidate.Type, "dhcp", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (criteria.TryGetValue(CriteriaVendorClassId, out var vci))
        {
            if (!candidate.Metadata.TryGetValue("vendorClassIdentifier", out var actualVci) ||
                !string.Equals(actualVci?.ToString(), vci, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (criteria.TryGetValue(CriteriaHostnamePattern, out var hostnamePattern))
        {
            if (!candidate.Metadata.TryGetValue("hostname", out var hostname) || hostname == null)
            {
                return false;
            }

            if (!(patterns ?? DiscoveryPatternMatcher.Default).IsMatch(pluginTypeId, CriteriaHostnamePattern, hostname.ToString()!, hostnamePattern))
            {
                return false;
            }
        }

        if (criteria.TryGetValue(CriteriaParameterRequestListContains, out var prlCodeStr) &&
            int.TryParse(prlCodeStr, out var prlCode))
        {
            if (!candidate.Metadata.TryGetValue("parameterRequestList", out var prlObj) || prlObj == null)
            {
                return false;
            }

            bool codeFound = false;
            if (prlObj is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in je.EnumerateArray())
                {
                    if (item.TryGetInt32(out var code) && code == prlCode)
                    {
                        codeFound = true;
                        break;
                    }
                }
            }
            else if (prlObj is IEnumerable<object?> prlList)
            {
                codeFound = prlList.Any(c => c?.ToString() == prlCodeStr);
            }

            if (!codeFound) return false;
        }

        return true;
    }
}
