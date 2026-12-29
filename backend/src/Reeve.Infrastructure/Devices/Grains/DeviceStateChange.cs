using System.Text.Json;

namespace Reeve.Infrastructure.Devices.Grains;

internal static class DeviceStateChange
{
    private const string TypedUpdateTime = "lastUpdateUtc";

    public static bool SameRawPayload(string? held, string? reported) => Same(held, reported, ignoredMember: null);

    public static bool SameTypedState(string? held, string? reported) => Same(held, reported, TypedUpdateTime);

    private static bool Same(string? held, string? reported, string? ignoredMember)
    {
        if (string.Equals(held, reported, StringComparison.Ordinal))
        {
            return true;
        }

        if (held is null || reported is null)
        {
            return false;
        }

        using var before = JsonDocument.Parse(held);
        using var after = JsonDocument.Parse(reported);
        return ignoredMember is not null
            && before.RootElement.ValueKind == JsonValueKind.Object
            && after.RootElement.ValueKind == JsonValueKind.Object
                ? SameMembers(before.RootElement, after.RootElement, ignoredMember)
                : JsonElement.DeepEquals(before.RootElement, after.RootElement);
    }

    private static bool SameMembers(JsonElement before, JsonElement after, string ignoredMember)
    {
        var count = 0;
        foreach (var member in before.EnumerateObject())
        {
            if (member.NameEquals(ignoredMember))
            {
                continue;
            }

            if (!after.TryGetProperty(member.Name, out var other) || !JsonElement.DeepEquals(member.Value, other))
            {
                return false;
            }

            count++;
        }

        return count == after.EnumerateObject().Count(member => !member.NameEquals(ignoredMember));
    }
}
