using System.Globalization;
using System.Text.Json;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintDefinitionJson
{
    public static bool Same(string? left, string? right)
    {
        if (left is null || right is null)
            return left == right;

        try
        {
            using var leftDocument = JsonDocument.Parse(left);
            using var rightDocument = JsonDocument.Parse(right);
            return JsonElement.DeepEquals(leftDocument.RootElement, rightDocument.RootElement) &&
                JsonNumbersMatch(leftDocument.RootElement, rightDocument.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return false;
        }
    }

    private static bool JsonNumbersMatch(JsonElement left, JsonElement right)
    {
        if (left.ValueKind == JsonValueKind.Number)
        {
            if (!decimal.TryParse(left.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out var leftNumber) ||
                !decimal.TryParse(right.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out var rightNumber))
                return left.GetRawText() == right.GetRawText();
            var leftBits = decimal.GetBits(leftNumber);
            var rightBits = decimal.GetBits(rightNumber);
            return leftNumber == rightNumber && (leftBits[3] >> 16 & 0x7f) == (rightBits[3] >> 16 & 0x7f);
        }

        if (left.ValueKind == JsonValueKind.Array)
            return left.GetArrayLength() == right.GetArrayLength() &&
                left.EnumerateArray().Zip(right.EnumerateArray()).All(pair => JsonNumbersMatch(pair.First, pair.Second));

        if (left.ValueKind != JsonValueKind.Object)
            return true;

        var leftProperties = left.EnumerateObject().ToArray();
        var rightProperties = right.EnumerateObject().ToArray();
        if (leftProperties.Length != rightProperties.Length ||
            leftProperties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != leftProperties.Length ||
            rightProperties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != rightProperties.Length)
            return false;

        var rightByName = rightProperties.ToDictionary(property => property.Name, StringComparer.Ordinal);
        return leftProperties.All(property => rightByName.TryGetValue(property.Name, out var other) &&
            JsonNumbersMatch(property.Value, other.Value));
    }
}
