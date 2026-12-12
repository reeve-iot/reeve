using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery.Matchers;

public static class DhcpMatcher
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

        if (criteria.TryGetValue(CriteriaVendorClassId, out var vci) &&
            (!candidate.Metadata.TryGetValue("vendorClassIdentifier", out var actualVci) || !string.Equals(actualVci?.ToString(), vci, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (criteria.TryGetValue(CriteriaHostnamePattern, out var hostnamePattern)
            && !HostnameMatches(candidate, hostnamePattern, patterns, pluginTypeId))
        {
            return false;
        }

        if (criteria.TryGetValue(CriteriaParameterRequestListContains, out var prlCodeStr) &&
            int.TryParse(prlCodeStr, out var prlCode)
            && !ParameterRequestListContains(candidate, prlCode, prlCodeStr))
        {
            return false;
        }

        return true;
    }

    private static bool HostnameMatches(DiscoveredCandidate candidate, string hostnamePattern, DiscoveryPatternMatcher? patterns, string? pluginTypeId)
    {
        if (!candidate.Metadata.TryGetValue("hostname", out var hostname) || hostname == null)
        {
            return false;
        }

        return (patterns ?? DiscoveryPatternMatcher.Default).IsMatch(pluginTypeId, CriteriaHostnamePattern, hostname.ToString()!, hostnamePattern);
    }

    private static bool ParameterRequestListContains(DiscoveredCandidate candidate, int prlCode, string prlCodeStr)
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

        return codeFound;
    }
}
