using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery.Matchers;

public static class BleMatcher
{
    private const string CriteriaManufacturerDataPrefix = "manufacturerDataPrefix";
    private const string CriteriaServiceUuid = "serviceUuid";
    private const string CriteriaNamePattern = "namePattern";

    public static bool Matches(
        DiscoveredCandidate candidate,
        IReadOnlyDictionary<string, string> criteria,
        DiscoveryPatternMatcher? patterns = null,
        string? pluginTypeId = null)
    {
        if (!string.Equals(candidate.Type, "ble", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (criteria.TryGetValue(CriteriaManufacturerDataPrefix, out var mfgPrefix)
            && !ManufacturerPrefixMatches(candidate, mfgPrefix))
        {
            return false;
        }

        if (criteria.TryGetValue(CriteriaServiceUuid, out var serviceUuid)
            && !ServiceUuidMatches(candidate, serviceUuid))
        {
            return false;
        }

        if (criteria.TryGetValue(CriteriaNamePattern, out var namePattern)
            && !NamePatternMatches(candidate, namePattern, patterns, pluginTypeId))
        {
            return false;
        }

        return true;
    }

    private static bool ManufacturerPrefixMatches(DiscoveredCandidate candidate, string mfgPrefix)
    {
        if (!candidate.Metadata.TryGetValue("manufacturerData", out var mfgDataObj) || mfgDataObj == null)
        {
            return false;
        }

        if (mfgDataObj is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            return AnyHexValueStartsWith(je, mfgPrefix);
        }

        if (mfgDataObj is IDictionary<string, object?> mfgDict)
        {
            return AnyDictionaryValueStartsWith(mfgDict, mfgPrefix);
        }

        return false;
    }

    private static bool AnyHexValueStartsWith(System.Text.Json.JsonElement je, string mfgPrefix)
    {
        foreach (var prop in je.EnumerateObject())
        {
            if (prop.Value.GetString() is { } hexVal &&
                hexVal.StartsWith(mfgPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AnyDictionaryValueStartsWith(IDictionary<string, object?> mfgDict, string mfgPrefix)
    {
        foreach (var v in mfgDict.Values)
        {
            if (v?.ToString()?.StartsWith(mfgPrefix, StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ServiceUuidMatches(DiscoveredCandidate candidate, string serviceUuid)
    {
        if (!candidate.Metadata.TryGetValue("serviceUUIDs", out var uuidsObj) || uuidsObj == null)
        {
            return false;
        }

        bool uuidMatched = false;
        if (uuidsObj is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in je.EnumerateArray())
            {
                if (string.Equals(item.GetString(), serviceUuid, StringComparison.OrdinalIgnoreCase))
                {
                    uuidMatched = true;
                    break;
                }
            }
        }
        else if (uuidsObj is IEnumerable<object?> uuidList)
        {
            uuidMatched = uuidList.Any(u =>
                string.Equals(u?.ToString(), serviceUuid, StringComparison.OrdinalIgnoreCase));
        }

        return uuidMatched;
    }

    private static bool NamePatternMatches(DiscoveredCandidate candidate, string namePattern, DiscoveryPatternMatcher? patterns, string? pluginTypeId)
    {
        if (!candidate.Metadata.TryGetValue("name", out var nameObj) || nameObj == null)
        {
            return false;
        }

        if (!(patterns ?? DiscoveryPatternMatcher.Default).IsMatch(pluginTypeId, CriteriaNamePattern, nameObj.ToString()!, namePattern))
        {
            return false;
        }
        return true;
    }
}
