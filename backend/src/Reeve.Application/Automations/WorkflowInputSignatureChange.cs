using System.Text.Json;

namespace Reeve.Application.Automations;

public sealed class WorkflowInputSignatureChange
{
    private readonly IReadOnlyDictionary<string, DeclaredParameter> previous;
    private readonly IReadOnlyDictionary<string, DeclaredParameter> current;

    private WorkflowInputSignatureChange(
        IReadOnlyDictionary<string, DeclaredParameter> previous,
        IReadOnlyDictionary<string, DeclaredParameter> current)
    {
        this.previous = previous;
        this.current = current;
        IsEmpty = previous.Count == current.Count
            && previous.All(entry => current.TryGetValue(entry.Key, out var now) && entry.Value.SameSignature(now));
    }

    public bool IsEmpty { get; }

    public static WorkflowInputSignatureChange Between(string? previousParametersJson, string? currentParametersJson) =>
        new(ParseDeclarations(previousParametersJson), ParseDeclarations(currentParametersJson));

    public static bool WouldNotDisable(string? baselineParametersJson, string? currentParametersJson, string? automationInputParametersJson) =>
        Between(baselineParametersJson, currentParametersJson).BreakageFor(automationInputParametersJson) is null;

    public string? BreakageFor(string? automationInputParametersJson)
    {
        if (IsEmpty)
            return null;

        var values = ParseValues(automationInputParametersJson);
        var problems = new List<string>();

        foreach (var (name, was) in previous)
        {
            if (!current.ContainsKey(name) && IsSupplied(values, name))
                problems.Add($"'{was.Label}' was removed or renamed, so the value this automation sets for it is no longer used.");
        }

        foreach (var (name, now) in current)
        {
            previous.TryGetValue(name, out var was);
            if (was is not null && was.SameSignature(now))
                continue;

            var retyped = was is not null && !SameType(was.Type, now.Type);
            if (now.IsRequired && IsMissing(now.Type, values, name))
                problems.Add(retyped && was!.IsRequired
                    ? $"'{now.Label}' changed type from {was.Type} to {now.Type}, and this automation's value does not fill it."
                    : $"'{now.Label}' is now required and this automation gives it no value.");
            else if (retyped && IsSupplied(values, name))
                problems.Add($"'{now.Label}' changed type from {was!.Type} to {now.Type}.");
        }

        return problems.Count == 0
            ? null
            : $"The workflow's input parameters changed: {string.Join(" ", problems)} Update this automation's inputs and re-enable it.";
    }

    private static bool SameType(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsSupplied(IReadOnlyDictionary<string, JsonElement> values, string name) =>
        values.TryGetValue(name, out var value) && !IsBlank(value);

    private static bool IsBlank(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => true,
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()),
        _ => false,
    };

    private static bool IsMissing(string type, IReadOnlyDictionary<string, JsonElement> values, string name)
    {
        if (type.Equals("boolean", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!values.TryGetValue(name, out var value))
            return true;
        if (PropertyTargets.TryReadArgument(type, out _))
            return !PropertyTargets.TryRead(value, out _);

        return IsBlank(value);
    }

    private static IReadOnlyDictionary<string, DeclaredParameter> ParseDeclarations(string? json)
    {
        var declared = new Dictionary<string, DeclaredParameter>(StringComparer.Ordinal);
        if (!TryParse(json, JsonValueKind.Array, out var root))
            return declared;

        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var name = ReadString(item, "name");
            if (string.IsNullOrEmpty(name) || declared.ContainsKey(name))
                continue;

            var type = ReadString(item, "type");
            if (string.IsNullOrWhiteSpace(type))
                return new Dictionary<string, DeclaredParameter>(StringComparer.Ordinal);

            var displayName = ReadString(item, "displayName");
            declared[name] = new DeclaredParameter(
                string.IsNullOrEmpty(displayName) ? name : displayName,
                type,
                TryGetProperty(item, "isRequired", out var required) && required.ValueKind == JsonValueKind.True);
        }

        return declared;
    }

    private static IReadOnlyDictionary<string, JsonElement> ParseValues(string? json)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (!TryParse(json, JsonValueKind.Object, out var root))
            return values;

        foreach (var property in root.EnumerateObject())
            values[property.Name] = property.Value;
        return values;
    }

    private static bool TryParse(string? json, JsonValueKind kind, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(json))
            return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            root = document.RootElement.Clone();
            return root.ValueKind == kind;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadString(JsonElement item, string property) =>
        TryGetProperty(item, property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryGetProperty(JsonElement item, string property, out JsonElement value)
    {
        foreach (var candidate in item.EnumerateObject())
        {
            if (candidate.Name.Equals(property, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private sealed record DeclaredParameter(string Label, string Type, bool IsRequired)
    {
        public bool SameSignature(DeclaredParameter other) => SameType(Type, other.Type) && IsRequired == other.IsRequired;
    }
}
