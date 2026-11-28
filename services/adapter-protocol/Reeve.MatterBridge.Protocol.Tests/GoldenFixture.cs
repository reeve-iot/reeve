using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.MatterBridge.Protocol.Tests;

internal static class GoldenFixture
{
    public const string RelativePath = "fixtures/matter-bridge-protocol.golden.json";

    public static JsonObject Root { get; } = Load();

    public static JsonNode Entry(string key)
    {
        var node = Root[key];
        if (node is null)
        {
            throw new InvalidOperationException(
                $"Golden fixture '{RelativePath}' has no entry for '{key}'. " +
                "Every record under test must have a representative instance in the fixture.");
        }

        return node;
    }

    private static JsonObject Load()
    {
        var assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        var path = Path.Combine(assemblyDir, RelativePath);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"Golden fixture not found at '{path}'. It must be copied next to the test assembly " +
                "(CopyToOutputDirectory) from Reeve.MatterBridge.Protocol/fixtures/.", path);
        }

        var json = File.ReadAllText(path);
        return (JsonObject)JsonNode.Parse(json)!;
    }

    public static bool DeepEquals(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (null, null):
                return true;
            case (null, _):
            case (_, null):
                return false;
        }

        switch (a)
        {
            case JsonObject oa when b is JsonObject ob:
            {
                if (oa.Count != ob.Count)
                {
                    return false;
                }

                foreach (var (key, value) in oa)
                {
                    if (!ob.TryGetPropertyValue(key, out var other) || !DeepEquals(value, other))
                    {
                        return false;
                    }
                }

                return true;
            }

            case JsonArray aa when b is JsonArray ab:
            {
                if (aa.Count != ab.Count)
                {
                    return false;
                }

                for (var i = 0; i < aa.Count; i++)
                {
                    if (!DeepEquals(aa[i], ab[i]))
                    {
                        return false;
                    }
                }

                return true;
            }

            case JsonValue va when b is JsonValue vb:
                return ScalarText(va) == ScalarText(vb);

            default:
                return false;
        }
    }

    private static string ScalarText(JsonValue value)
    {
        var element = value.GetValue<JsonElement>();
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture),
            JsonValueKind.String => "s:" + element.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "null",
            _ => element.GetRawText(),
        };
    }
}
