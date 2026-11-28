using System.Text.Json;

namespace Reeve.Application.Versioning;

public static class CompatibilityManifest
{
    public static CompatibilityRange FromJson(string? manifestJson)
    {
        if (string.IsNullOrWhiteSpace(manifestJson)) return new CompatibilityRange(null, null);
        try
        {
            using var doc = JsonDocument.Parse(manifestJson);
            return FromElement(doc.RootElement);
        }
        catch (JsonException)
        {
            return new CompatibilityRange(null, null);
        }
    }

    public static CompatibilityRange FromElement(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return new CompatibilityRange(null, null);

        string? min = null;
        string? max = null;

        if (TryGetProperty(root, "compatibility", out var compat) && compat.ValueKind == JsonValueKind.Object)
        {
            min = ReadString(compat, "minAppVersion");
            max = ReadString(compat, "maxAppVersion");
        }

        min ??= ReadString(root, "minBackendVersion");

        return CompatibilityRange.Parse(min, max);
    }

    public static (string Field, string Value)? FindUnparseableFloor(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (TryGetProperty(root, "compatibility", out var compat) && compat.ValueKind == JsonValueKind.Object
            && ReadString(compat, "minAppVersion") is { } app && !SemVer.TryParse(app, out _))
            return ("compatibility.minAppVersion", app);
        if (ReadString(root, "minBackendVersion") is { } floor && !SemVer.TryParse(floor, out _))
            return ("minBackendVersion", floor);
        return null;
    }

    private static string? ReadString(JsonElement element, string name)
    {
        if (TryGetProperty(element, name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var value = prop.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        return null;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
