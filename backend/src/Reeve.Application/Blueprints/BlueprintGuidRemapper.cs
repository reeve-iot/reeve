using System.Text.Json;

namespace Reeve.Application.Blueprints;

public static class BlueprintGuidRemapper
{
    private static bool IsGuidShaped(string value)
        => value.Length == 36
           && value[8] == '-' && value[13] == '-' && value[18] == '-' && value[23] == '-'
           && Guid.TryParseExact(value, "D", out _);

    public static (string RemappedJson, IReadOnlyDictionary<string, string> GuidMap) Remap(
        string workflowJson)
    {
        using var doc = JsonDocument.Parse(workflowJson);
        var guidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        using var ms = new System.IO.MemoryStream();
        using var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false });
        RemapElement(writer, doc.RootElement, guidMap, inInputs: false);
        writer.Flush();

        return (System.Text.Encoding.UTF8.GetString(ms.ToArray()), guidMap);
    }

    private static void RemapElement(
        Utf8JsonWriter writer,
        JsonElement element,
        Dictionary<string, string> guidMap,
        bool inInputs)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject())
                {
                    writer.WritePropertyName(prop.Name);
                    var childInInputs = inInputs ||
                        string.Equals(prop.Name, "inputs", StringComparison.OrdinalIgnoreCase);
                    RemapElement(writer, prop.Value, guidMap, childInInputs);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    RemapElement(writer, item, guidMap, inInputs);
                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                var str = element.GetString() ?? "";
                if (!inInputs && IsGuidShaped(str))
                {
                    if (!guidMap.TryGetValue(str, out var newGuid))
                    {
                        newGuid = Guid.NewGuid().ToString("D");
                        guidMap[str] = newGuid;
                    }
                    writer.WriteStringValue(newGuid);
                }
                else
                {
                    writer.WriteStringValue(str);
                }
                break;

            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText());
                break;

            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;

            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;

            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
        }
    }
}
