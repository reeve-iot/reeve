using System.Text.RegularExpressions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery.Matchers;

public sealed class SsdpMatcher
{
    private const string CriteriaServiceType = "serviceType";
    private const string CriteriaServerPattern = "serverPattern";

    public static bool Matches(DiscoveredCandidate candidate, IReadOnlyDictionary<string, string> criteria)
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

            if (!Regex.IsMatch(server.ToString()!, serverPattern, RegexOptions.IgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
