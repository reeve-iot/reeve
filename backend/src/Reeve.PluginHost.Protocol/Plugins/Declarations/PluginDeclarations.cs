using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Plugins.Declarations;

public static class PluginDeclarations
{
    private const string SchemaVersionMember = "schemaVersion";

    private static readonly HashSet<string> DictionaryMembers = new(["criteria", "prefill"], StringComparer.Ordinal);

    private static readonly JsonSerializerOptions RequiredMembers = new(PluginDeclarationJsonContext.Default.Options)
    {
        TypeInfoResolver = PluginDeclarationJsonContext.Default.WithAddedModifier(RequireEveryMember),
    };

    private static readonly JsonTypeInfo<PluginDeclaration> StrictInfo = (JsonTypeInfo<PluginDeclaration>)RequiredMembers.GetTypeInfo(typeof(PluginDeclaration));

    public static PluginDeclaration Of(PluginTypeDescriptor descriptor) =>
        new(PluginDeclarationSchema.Current, descriptor.Factory, descriptor.Parts);

    public static JsonNode ToNode(PluginDeclaration declaration) =>
        JsonSerializer.SerializeToNode(declaration, PluginDeclarationJsonContext.Default.PluginDeclaration)!;

    public static PluginDeclarationReading Read(JsonElement section)
    {
        if (section.ValueKind != JsonValueKind.Object)
        {
            return Problem("The declaration is not an object.");
        }

        if (!section.TryGetProperty(SchemaVersionMember, out var versionElement)
            || versionElement.ValueKind != JsonValueKind.Number
            || !versionElement.TryGetInt32(out var version))
        {
            return Problem($"The declaration is malformed at {PathOf("$." + SchemaVersionMember)}.");
        }

        if (version < PluginDeclarationSchema.Minimum)
        {
            return Problem(
                $"The declaration has schema version {version.ToString(CultureInfo.InvariantCulture)}; this build reads {PluginDeclarationSchema.Minimum.ToString(CultureInfo.InvariantCulture)} and later. Pack the plugin again with a current reeve-plugindev.");
        }

        PluginDeclaration? declaration;
        try
        {
            declaration = section.Deserialize(StrictInfo);
        }
        catch (JsonException exception)
        {
            return Problem($"The declaration is malformed at {PathOf(exception.Path)}.");
        }

        declaration = declaration! with { SchemaVersion = PluginDeclarationSchema.Current };
        var refusal = PluginDeclarationRules.Refusal(declaration);
        return refusal is null ? new PluginDeclarationReading(declaration, null) : Problem(refusal);
    }

    public static string Canonical(PluginDeclaration declaration)
    {
        using var tree = Tree(declaration);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(writer, tree.RootElement, top: true);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string? FirstDifference(PluginDeclaration expected, PluginDeclaration actual)
    {
        using var left = Tree(expected);
        using var right = Tree(actual);
        return Differ(left.RootElement, right.RootElement, string.Empty, top: true);
    }

    private static void RequireEveryMember(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        foreach (var property in info.Properties)
        {
            property.IsRequired = true;
        }
    }

    private static PluginDeclarationReading Problem(string problem) => new(null, problem);

    private static string PathOf(string? jsonPath)
    {
        var rest = string.IsNullOrEmpty(jsonPath) ? string.Empty : jsonPath.TrimStart('$');
        var cut = rest.Length;
        foreach (var dictionary in DictionaryMembers)
        {
            var at = 0;
            while ((at = rest.IndexOf("." + dictionary, at, StringComparison.Ordinal)) >= 0)
            {
                var end = at + 1 + dictionary.Length;
                if (end == rest.Length || rest[end] is '.' or '[')
                {
                    cut = Math.Min(cut, end);
                    break;
                }

                at = end;
            }
        }

        return PluginDeclarationSchema.Member + rest[..cut];
    }

    private static JsonDocument Tree(PluginDeclaration declaration) =>
        JsonSerializer.SerializeToDocument(declaration, PluginDeclarationJsonContext.Default.PluginDeclaration);

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element, bool top)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var member in Members(element, top))
                {
                    writer.WritePropertyName(member.Name);
                    WriteCanonical(writer, member.Value, top: false);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item, top: false);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static List<JsonProperty> Members(JsonElement element, bool top) =>
        element.EnumerateObject()
            .Where(member => !top || member.Name != SchemaVersionMember)
            .OrderBy(member => member.Name, StringComparer.Ordinal)
            .ToList();

    private static string? Differ(JsonElement expected, JsonElement actual, string path, bool top)
    {
        if (expected.ValueKind != actual.ValueKind)
        {
            return path;
        }

        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                return DifferObjects(expected, actual, path, top);
            case JsonValueKind.Array:
                return DifferArrays(expected, actual, path);
            case JsonValueKind.String:
                return string.Equals(expected.GetString(), actual.GetString(), StringComparison.Ordinal) ? null : path;
            case JsonValueKind.Number:
                return expected.GetRawText() == actual.GetRawText() ? null : path;
            default:
                return null;
        }
    }

    private static string? DifferObjects(JsonElement expected, JsonElement actual, string path, bool top)
    {
        var left = Members(expected, top);
        var right = Members(actual, top);
        if (!left.Select(member => member.Name).SequenceEqual(right.Select(member => member.Name), StringComparer.Ordinal))
        {
            return path;
        }

        for (var index = 0; index < left.Count; index++)
        {
            var childPath = path.Length == 0 ? left[index].Name : path + "." + left[index].Name;
            var difference = Differ(left[index].Value, right[index].Value, childPath, top: false);
            if (difference is not null)
            {
                return DictionaryMembers.Contains(left[index].Name) ? childPath : difference;
            }
        }

        return null;
    }

    private static string? DifferArrays(JsonElement expected, JsonElement actual, string path)
    {
        var left = expected.EnumerateArray().ToList();
        var right = actual.EnumerateArray().ToList();
        if (left.Count != right.Count)
        {
            return path;
        }

        for (var index = 0; index < left.Count; index++)
        {
            var difference = Differ(left[index], right[index], path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]", top: false);
            if (difference is not null)
            {
                return difference;
            }
        }

        return null;
    }
}
