using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.PluginDev.Observe;

internal static class ObserveCheckpoints
{
    public static string? Problem(string? baseline, string? owner, string? follower)
    {
        if (IsEmpty(owner))
            return "the owner's checkpoint is empty or not JSON after the replay, so there is nothing to hold the follower to";
        if (Unchanged(baseline, owner))
            return "the owner's checkpoint is the same before and after the replay, so it does not carry the frames the owner ingested";
        if (IsEmpty(follower))
            return "the follower's checkpoint is empty or not JSON, so the frames it observed left no state behind";
        return null;
    }

    public static bool IsEmpty(string? json) => Parse(json) switch
    {
        null => true,
        JsonObject o => o.Count == 0,
        JsonArray a => a.Count == 0,
        _ => false,
    };

    public static JsonNode? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Unchanged(string? baseline, string? owner) =>
        JsonStructuralDiff.FirstDifference(Parse(baseline), Parse(owner)) is null;
}
