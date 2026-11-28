using System.Globalization;
using System.Text.Json.Nodes;

namespace Reeve.PluginDev.Observe;

internal sealed record JsonDifference(string Path, string Owner, string Follower);

internal static class JsonStructuralDiff
{
    private const string Missing = "(absent)";

    public static JsonDifference? FirstDifference(JsonNode? owner, JsonNode? follower) => Compare(owner, follower, "$");

    private static JsonDifference? Compare(JsonNode? owner, JsonNode? follower, string path)
    {
        if (owner is null || follower is null)
            return owner is null && follower is null ? null : new JsonDifference(path, Text(owner), Text(follower));

        return (owner, follower) switch
        {
            (JsonObject a, JsonObject b) => CompareObjects(a, b, path),
            (JsonArray a, JsonArray b) => CompareArrays(a, b, path),
            (JsonValue a, JsonValue b) => CompareValues(a, b, path),
            _ => new JsonDifference(path, Text(owner), Text(follower)),
        };
    }

    private static JsonDifference? CompareObjects(JsonObject owner, JsonObject follower, string path)
    {
        var names = owner.Select(p => p.Key).Union(follower.Select(p => p.Key), StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal);
        foreach (var name in names)
        {
            var hasOwner = owner.TryGetPropertyValue(name, out var left);
            var hasFollower = follower.TryGetPropertyValue(name, out var right);
            var child = $"{path}.{name}";
            if (hasOwner != hasFollower)
                return new JsonDifference(child, hasOwner ? Text(left) : Missing, hasFollower ? Text(right) : Missing);
            if (Compare(left, right, child) is { } difference) return difference;
        }
        return null;
    }

    private static JsonDifference? CompareArrays(JsonArray owner, JsonArray follower, string path)
    {
        for (var i = 0; i < Math.Min(owner.Count, follower.Count); i++)
            if (Compare(owner[i], follower[i], $"{path}[{i}]") is { } difference) return difference;
        if (owner.Count == follower.Count) return null;
        var index = Math.Min(owner.Count, follower.Count);
        return new JsonDifference($"{path}[{index}]",
            index < owner.Count ? Text(owner[index]) : Missing,
            index < follower.Count ? Text(follower[index]) : Missing);
    }

    private static JsonDifference? CompareValues(JsonValue owner, JsonValue follower, string path)
    {
        if (Number(owner) is { } a && Number(follower) is { } b)
            return a == b ? null : new JsonDifference(path, Text(owner), Text(follower));
        var left = Text(owner);
        var right = Text(follower);
        return string.Equals(left, right, StringComparison.Ordinal) ? null : new JsonDifference(path, left, right);
    }

    private static decimal? Number(JsonValue value) =>
        value.TryGetValue<decimal>(out var number) ? number
        : decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : null;

    private static string Text(JsonNode? node) => node?.ToJsonString() ?? "null";
}
