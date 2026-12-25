using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Application.Plugins;

namespace Reeve.Infrastructure.Plugins;

internal static class AutoUpdateParkAnomalies
{
    private static readonly HashSet<string> JudgedEachPass = new(StringComparer.Ordinal)
    {
        PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason,
        PluginAnomalyCodes.HostsChanged,
        PluginAnomalyCodes.DeviceTypesNeedChoice,
        PluginInstallFailedException.PoolPythonUnfitReason,
    };

    private readonly record struct Entry(string? Code, string? Severity, string? Previous, string? Candidate);

    internal static string Serialize(IEnumerable<PluginUpdateAnomaly> anomalies)
        => JsonSerializer.Serialize(anomalies.Select(a => new { a.Code, a.Severity, a.Previous, a.Candidate }));

    internal static string? Refresh(string? storedJson, IReadOnlyList<PluginUpdateAnomaly> current)
    {
        var stored = Stored(storedJson);
        var currentCodes = current.Select(a => a.Code).ToHashSet(StringComparer.Ordinal);
        var kept = stored
            .Where(node => Read(node).Code is { } code && !JudgedEachPass.Contains(code) && !currentCodes.Contains(code))
            .ToList();
        var refreshed = current.Select(a => new Entry(a.Code, a.Severity, a.Previous, a.Candidate))
            .Concat(kept.Select(Read))
            .ToList();
        if (refreshed.Count == 0 || SameEntries(refreshed, stored.Select(Read).ToList()))
            return null;

        var fresh = JsonNode.Parse(Serialize(current))!.AsArray();
        foreach (var node in kept)
            fresh.Add(node.DeepClone());
        return fresh.ToJsonString();
    }

    internal static bool AwaitsOperator(Reeve.Domain.Entities.PluginAutoUpdateSubscription sub, string candidate)
        => string.Equals(sub.PendingApprovalVersion, candidate, StringComparison.Ordinal)
            && Codes(sub.PendingApprovalAnomaliesJson).Any(code => !JudgedEachPass.Contains(code));

    internal static IReadOnlyList<string> Codes(string? json)
        => Stored(json).Select(node => Read(node).Code).OfType<string>().ToList();

    private static bool SameEntries(IReadOnlyList<Entry> left, IReadOnlyList<Entry> right)
        => left.Count == right.Count
            && left.GroupBy(e => e).All(group => right.Count(e => e == group.Key) == group.Count());

    private static List<JsonNode> Stored(string? storedJson)
    {
        if (string.IsNullOrWhiteSpace(storedJson)) return [];
        try
        {
            return JsonNode.Parse(storedJson) is JsonArray array ? array.OfType<JsonNode>().ToList() : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static Entry Read(JsonNode node)
        => node is JsonObject obj
            ? new Entry(Text(obj, "Code"), Text(obj, "Severity"), Text(obj, "Previous"), Text(obj, "Candidate"))
            : default;

    private static string? Text(JsonObject obj, string name)
        => obj.TryGetPropertyValue(name, out var value) && value is JsonValue scalar
            && scalar.TryGetValue<string>(out var text) ? text : null;
}
