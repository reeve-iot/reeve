using System.Text.Json;

namespace Reeve.Application.Dashboard;

public static class DashboardUrlSchemeValidator
{
    private static readonly string[] BlockedSchemes =
    [
        "javascript:",
        "data:",
        "vbscript:",
        "file:",
        "blob:",
    ];

    private const int MaxValidationDepth = 128;

    public static void ValidateDefinitionJson(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson))
            return;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(definitionJson, new JsonDocumentOptions { MaxDepth = MaxValidationDepth });
        }
        catch (JsonException)
        {
            throw new ArgumentException(
                "Dashboard definition is malformed or nested too deeply to validate.", nameof(definitionJson));
        }

        using (doc)
        {
            ValidateElement(doc.RootElement, "$");
        }
    }

    private static void ValidateElement(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                ValidateObject(element, path);
                break;

            case JsonValueKind.Array:
                int index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    ValidateElement(item, $"{path}[{index}]");
                    index++;
                }
                break;
        }
    }

    private static void ValidateObject(JsonElement obj, string path)
    {
        foreach (var property in obj.EnumerateObject())
        {
            var propPath = $"{path}.{property.Name}";

            if (IsDisplayUrlField(property.Name))
            {
                ScanUrlBearingValue(property.Value, propPath);
            }
            else
            {
                ValidateElement(property.Value, propPath);
            }
        }
    }

    private static void ScanUrlBearingValue(JsonElement value, string path)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                AssertSafeScheme(value.GetString(), path);
                break;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    ScanUrlBearingValue(item, $"{path}[{index}]");
                    index++;
                }
                break;

            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    ScanUrlBearingValue(property.Value, $"{path}.{property.Name}");
                }
                break;
        }
    }

    private static readonly string[] UrlSuffixes = ["url", "href", "src", "uri", "link"];

    private static bool IsDisplayUrlField(string propertyName)
    {
        if (UrlSuffixes.Contains(propertyName, StringComparer.OrdinalIgnoreCase))
            return true;

        foreach (var suffix in UrlSuffixes)
        {
            if (propertyName.Length <= suffix.Length)
                continue;

            if (!propertyName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                continue;

            return true;
        }

        return false;
    }

    private static void AssertSafeScheme(string? url, string fieldPath)
    {
        if (string.IsNullOrEmpty(url))
            return;

        var normalized = RemoveUrlControlChars(url).TrimStart().ToLowerInvariant();

        foreach (var blocked in BlockedSchemes)
        {
            if (normalized.StartsWith(blocked, StringComparison.Ordinal))
            {
                var schemeEnd = normalized.IndexOf(':', StringComparison.Ordinal) + 1;
                var scheme = normalized[..schemeEnd];
                throw new ArgumentException(
                    $"Field '{fieldPath}' contains a URL with a disallowed scheme '{scheme}'. " +
                    "Only http and https URLs (or relative paths) are permitted for display fields.",
                    fieldPath);
            }
        }
    }

    private static string RemoveUrlControlChars(string url)
    {
        var hasControl = false;
        foreach (var ch in url)
        {
            if (char.IsControl(ch))
            {
                hasControl = true;
                break;
            }
        }

        if (!hasControl)
            return url;

        var buffer = new System.Text.StringBuilder(url.Length);
        foreach (var ch in url)
        {
            if (char.IsControl(ch))
                continue;
            buffer.Append(ch);
        }

        return buffer.ToString();
    }
}
