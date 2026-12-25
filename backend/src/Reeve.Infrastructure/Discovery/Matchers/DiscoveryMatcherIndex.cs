using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery.Matchers;

public sealed record DiscoveryMatcher(
    string PluginTypeId,
    string? Type,
    IReadOnlyDictionary<string, string> Criteria,
    IReadOnlyDictionary<string, string>? Prefill)
{
    public static IReadOnlyList<DiscoveryMatcher> From(string pluginTypeId, IEnumerable<PluginDiscoveryMatcher> declared) =>
        declared
            .Select(matcher => new DiscoveryMatcher(pluginTypeId, matcher.Type, matcher.Criteria, matcher.Prefill))
            .ToList();
}

public sealed class DiscoveryMatcherIndex
{
    private readonly Dictionary<string, IReadOnlyList<DiscoveryMatcher>> byType;
    private readonly IReadOnlyList<DiscoveryMatcher> typeless;
    private readonly ReadOnlyCollection<DiscoveryMatcher> all;
    private readonly ILogger? logger;
    private readonly DiscoveryPatternMatcher patterns;

    public DiscoveryMatcherIndex(IReadOnlyList<DiscoveryMatcher> matchers, ILogger? logger = null)
    {
        this.logger = logger;
        patterns = logger is null ? DiscoveryPatternMatcher.Default : new DiscoveryPatternMatcher(DiscoveryPatternMatcher.DefaultTimeout, logger);
        all = matchers.ToList().AsReadOnly();
        var typed = matchers.Where(m => !string.IsNullOrWhiteSpace(m.Type));
        var grouped = typed
            .GroupBy(m => m.Type!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<DiscoveryMatcher>)g.ToList().AsReadOnly(),
                StringComparer.OrdinalIgnoreCase);
        byType = grouped;

        typeless = matchers.Where(m => string.IsNullOrWhiteSpace(m.Type)).ToList().AsReadOnly();
    }

    public IReadOnlyDictionary<string, IReadOnlyList<DiscoveryMatcher>> ByType => byType;

    public IEnumerable<string> ServiceTypesOf(string type) =>
        byType.GetValueOrDefault(type, [])
            .SelectMany(matcher => matcher.Criteria)
            .Where(criterion => string.Equals(criterion.Key, "serviceType", StringComparison.OrdinalIgnoreCase))
            .Select(criterion => criterion.Value);

    public bool HasMatchersFor(string pluginTypeId) => all.Any(m => IsOwnedBy(m, pluginTypeId));

    public DiscoveryMatcherIndex WithMatchersOf(string pluginTypeId, IReadOnlyList<DiscoveryMatcher> matchers)
    {
        if (matchers.Count == 0 && !HasMatchersFor(pluginTypeId))
            return this;

        var replaced = new List<DiscoveryMatcher>(all.Count + matchers.Count);
        var placed = false;
        foreach (var matcher in all)
        {
            if (!IsOwnedBy(matcher, pluginTypeId))
            {
                replaced.Add(matcher);
            }
            else if (!placed)
            {
                replaced.AddRange(matchers);
                placed = true;
            }
        }

        if (!placed)
            replaced.AddRange(matchers);

        return new DiscoveryMatcherIndex(replaced, logger);
    }

    private static bool IsOwnedBy(DiscoveryMatcher matcher, string pluginTypeId) =>
        string.Equals(matcher.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase);

    public string? Match(DiscoveredCandidate candidate)
    {
        if (byType.TryGetValue(candidate.Type, out var matchers))
        {
            foreach (var matcher in matchers)
            {
                if (Matches(candidate, matcher))
                {
                    return matcher.PluginTypeId;
                }
            }
        }

        foreach (var matcher in typeless)
        {
            if (MatchGeneric(candidate, matcher.Criteria))
            {
                return matcher.PluginTypeId;
            }
        }

        return null;
    }

    public (string PluginTypeId, IReadOnlyDictionary<string, string>? Prefill)? MatchWithPrefill(DiscoveredCandidate candidate)
    {
        if (byType.TryGetValue(candidate.Type, out var matchers))
        {
            foreach (var matcher in matchers)
            {
                if (Matches(candidate, matcher))
                {
                    return (matcher.PluginTypeId, matcher.Prefill);
                }
            }
        }

        foreach (var matcher in typeless)
        {
            if (MatchGeneric(candidate, matcher.Criteria))
            {
                return (matcher.PluginTypeId, matcher.Prefill);
            }
        }

        return null;
    }

    private bool Matches(DiscoveredCandidate candidate, DiscoveryMatcher matcher)
    {
        return matcher.Type!.ToLowerInvariant() switch
        {
            "ssdp"  => SsdpMatcher.Matches(candidate, matcher.Criteria, patterns, matcher.PluginTypeId),
            "usb"   => UsbMatcher.Matches(candidate, matcher.Criteria, patterns, matcher.PluginTypeId),
            "ble"   => BleMatcher.Matches(candidate, matcher.Criteria, patterns, matcher.PluginTypeId),
            "dhcp"  => DhcpMatcher.Matches(candidate, matcher.Criteria, patterns, matcher.PluginTypeId),
            _       => MatchGeneric(candidate, matcher.Criteria)
        };
    }

    private static bool MatchGeneric(DiscoveredCandidate candidate, IReadOnlyDictionary<string, string> criteria)
    {
        foreach (var (key, value) in criteria)
        {
            if (!candidate.Metadata.TryGetValue(key, out var candidateValue)
                || !string.Equals(candidateValue?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }
}
