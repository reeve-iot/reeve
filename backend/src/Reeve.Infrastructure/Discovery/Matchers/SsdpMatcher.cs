using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery.Matchers;

public static class SsdpMatcher
{
    private const string CriteriaServiceType = "serviceType";
    private const string CriteriaServerPattern = "serverPattern";

    public static bool Matches(
        DiscoveredCandidate candidate,
        IReadOnlyDictionary<string, string> criteria,
        DiscoveryPatternMatcher? patterns = null,
        string? pluginTypeId = null)
    {
        if (!string.Equals(candidate.Type, "ssdp", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (criteria.TryGetValue(CriteriaServiceType, out var expectedSt))
        {
            if (!candidate.Metadata.TryGetValue("st", out var actualSt) ||
                !string.Equals(actualSt?.ToString(), expectedSt, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (criteria.TryGetValue(CriteriaServerPattern, out var serverPattern))
        {
            if (!candidate.Metadata.TryGetValue("server", out var server) || server == null)
            {
                return false;
            }

            if (!(patterns ?? DiscoveryPatternMatcher.Default).IsMatch(pluginTypeId, CriteriaServerPattern, server.ToString()!, serverPattern))
            {
                return false;
            }
        }

        return true;
    }
}
