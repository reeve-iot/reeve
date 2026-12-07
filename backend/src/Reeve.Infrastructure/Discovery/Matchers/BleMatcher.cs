using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery.Matchers;

public sealed class BleMatcher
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

        if (criteria.TryGetValue(CriteriaManufacturerDataPrefix, out var mfgPrefix))
        {
            if (!candidate.Metadata.TryGetValue("manufacturerData", out var mfgDataObj) || mfgDataObj == null)
            {
                return false;
            }

            bool prefixMatched = false;
            if (mfgDataObj is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var prop in je.EnumerateObject())
                {
                    if (prop.Value.GetString() is { } hexVal &&
                        hexVal.StartsWith(mfgPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        prefixMatched = true;
                        break;
                    }
                }
            }
            else if (mfgDataObj is IDictionary<string, object?> mfgDict)
            {
                foreach (var v in mfgDict.Values)
                {
                    if (v?.ToString()?.StartsWith(mfgPrefix, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        prefixMatched = true;
                        break;
                    }
                }
            }

            if (!prefixMatched) return false;
        }

        if (criteria.TryGetValue(CriteriaServiceUuid, out var serviceUuid))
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

            if (!uuidMatched) return false;
        }

        if (criteria.TryGetValue(CriteriaNamePattern, out var namePattern))
        {
            if (!candidate.Metadata.TryGetValue("name", out var nameObj) || nameObj == null)
            {
                return false;
            }

            if (!(patterns ?? DiscoveryPatternMatcher.Default).IsMatch(pluginTypeId, CriteriaNamePattern, nameObj.ToString()!, namePattern))
            {
                return false;
            }
        }

        return true;
    }
}
