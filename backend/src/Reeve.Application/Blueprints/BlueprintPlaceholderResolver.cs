using System.Text.Json;
using System.Text.RegularExpressions;

namespace Reeve.Application.Blueprints;

public static class BlueprintPlaceholderResolver
{
    private static readonly Regex PlaceholderRegex =
        new(@"\{\{input\.([A-Za-z_][A-Za-z0-9_]*)\}\}", RegexOptions.Compiled);

    public static string Resolve(
        string workflowJson,
        IReadOnlyDictionary<string, object?> bindings,
        IReadOnlyList<BlueprintInputDefinition> inputDefinitions)
    {
        using var doc = JsonDocument.Parse(workflowJson);
        var writer = new System.IO.StringWriter();
        var jsonWriter = new Utf8JsonWriter(System.Text.Encoding.UTF8.GetPreamble().Length == 0
            ? System.IO.Stream.Null
            : System.IO.Stream.Null);

        using var ms = new System.IO.MemoryStream();
        using var utf8Writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false });
        WriteElement(utf8Writer, doc.RootElement, bindings, inputDefinitions);
        utf8Writer.Flush();
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteElement(
        Utf8JsonWriter writer,
        JsonElement element,
        IReadOnlyDictionary<string, object?> bindings,
        IReadOnlyList<BlueprintInputDefinition> inputDefinitions)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject())
                {
                    writer.WritePropertyName(prop.Name);
                    WriteElement(writer, prop.Value, bindings, inputDefinitions);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteElement(writer, item, bindings, inputDefinitions);
                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                var raw = element.GetString() ?? "";
                var resolved = ResolveString(raw, bindings, inputDefinitions);

                var exactMatch = PlaceholderRegex.Match(raw);
                if (exactMatch.Success && exactMatch.Value == raw)
                {
                    var inputName = exactMatch.Groups[1].Value;
                    if (bindings.TryGetValue(inputName, out var bound))
                    {
                        WriteBindingValue(writer, bound, inputName, inputDefinitions);
                        return;
                    }
                }

                writer.WriteStringValue(resolved);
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

    private static void WriteBindingValue(
        Utf8JsonWriter writer,
        object? bound,
        string inputName,
        IReadOnlyList<BlueprintInputDefinition> inputDefinitions)
    {
        if (bound == null)
        {
            writer.WriteNullValue();
            return;
        }

        var def = inputDefinitions.FirstOrDefault(d => d.Name == inputName);

        switch (bound)
        {
            case JsonElement je:
                je.WriteTo(writer);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case float f:
                writer.WriteNumberValue(f);
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case TimeRangeValue trv:
                writer.WriteStartObject();
                writer.WriteString("start", trv.Start);
                writer.WriteString("end", trv.End);
                writer.WriteEndObject();
                break;
            default:
                var json = JsonSerializer.Serialize(bound);
                writer.WriteRawValue(json);
                break;
        }
    }

    private static string ResolveString(
        string value,
        IReadOnlyDictionary<string, object?> bindings,
        IReadOnlyList<BlueprintInputDefinition> inputDefinitions)
    {
        return PlaceholderRegex.Replace(value, match =>
        {
            var inputName = match.Groups[1].Value;
            if (!bindings.TryGetValue(inputName, out var bound))
                return match.Value;

            return bound switch
            {
                null => "",
                JsonElement je => je.ValueKind == JsonValueKind.String
                    ? je.GetString() ?? ""
                    : je.GetRawText(),
                string s => s,
                _ => Convert.ToString(bound, System.Globalization.CultureInfo.InvariantCulture) ?? ""
            };
        });
    }
}
