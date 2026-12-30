using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class AutomationInputReferenceReader
{
    private const string SceneTerm = "Scene";

    private readonly record struct Binding(string Parameter, Guid DeviceId, PropertyRef? Target);

    public static IReadOnlySet<Guid> BoundDevices(string? valuesJson, string? parametersJson) =>
        Bindings(valuesJson, parametersJson).Select(binding => binding.DeviceId).ToHashSet();

    public static IReadOnlyList<(string Parameter, Guid DeviceId)> BoundDeviceParameters(string? valuesJson, string? parametersJson) =>
        Bindings(valuesJson, parametersJson).Select(binding => (binding.Parameter, binding.DeviceId)).ToArray();

    public static IReadOnlyList<(string Parameter, Guid SceneId)> BoundSceneParameters(string? valuesJson, string? parametersJson)
    {
        var values = ReadValues(valuesJson);
        var bound = new List<(string, Guid)>();
        foreach (var (name, type) in DeclaredTypes(parametersJson))
        {
            if (type.TrimEnd('?') == SceneTerm && values.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(StoredJsonString.Read(value), out var sceneId) && sceneId != Guid.Empty)
                bound.Add((name, sceneId));
        }
        return bound;
    }

    public static IReadOnlyList<DeviceReference> Read(Guid automationId, string? valuesJson, string? parametersJson,
        string? definitionJson, IReadOnlyDictionary<Guid, string> deviceTypes) =>
        Read(automationId, valuesJson, parametersJson, definitionJson, deviceTypes, _ => null);

    public static IReadOnlyList<DeviceReference> Read(Guid automationId, string? valuesJson, string? parametersJson,
        string? definitionJson, IReadOnlyDictionary<Guid, string> deviceTypes, Func<Guid, WorkflowVersionView?> viewOf)
    {
        var supplied = Supplied(valuesJson, parametersJson);
        if (supplied.Count == 0) return [];
        var definition = ReadDefinition(definitionJson);
        var view = definition is null ? null : new WorkflowVersionView(Guid.Empty, definition, WorkflowInputTracer.Trace(definition));
        var references = new WalkedReferences("automation", automationId, id => deviceTypes.GetValueOrDefault(id));
        var writing = new HashSet<string>(StringComparer.Ordinal);

        static string Name(string parameter, string? key) =>
            key is null ? ReferenceText.Compose("input", parameter) : ReferenceText.Compose("input", parameter, key);

        if (view is not null)
            WorkflowInputWalk.Run(view, 0, supplied, viewOf, use =>
            {
                references.Add(use, Name);
                if (use.IsWrite) writing.UnionWith(use.OwnParams);
            });

        foreach (var binding in Bindings(valuesJson, parametersJson))
        {
            if (binding.Target is { } target)
                references.PutTarget(key => Name(binding.Parameter, key), target, writing.Contains(binding.Parameter));
            else
                references.Put(Name(binding.Parameter, null), binding.DeviceId, null, false);
        }
        return references.Result();
    }

    private static Dictionary<string, SuppliedValue> Supplied(string? valuesJson, string? parametersJson)
    {
        var values = ReadValues(valuesJson);
        var supplied = new Dictionary<string, SuppliedValue>(StringComparer.Ordinal);
        foreach (var (name, type) in DeclaredTypes(parametersJson))
        {
            if (!values.TryGetValue(name, out var value)) continue;
            if (IsProperty(type))
            {
                if (TryReadTarget(value, out var target)) supplied[name] = SuppliedValue.Of(target, name);
            }
            else if (value.ValueKind == JsonValueKind.String && StoredJsonString.Read(value) is { } text)
                supplied[name] = new SuppliedValue(text, name, DeviceSubtypes.IsDeviceTerm(type));
        }
        return supplied;
    }

    private static List<Binding> Bindings(string? valuesJson, string? parametersJson)
    {
        var result = new List<Binding>();
        var values = ReadValues(valuesJson);
        foreach (var (name, type) in DeclaredTypes(parametersJson))
        {
            if (!values.TryGetValue(name, out var value)) continue;
            if (IsProperty(type))
            {
                if (TryReadTarget(value, out var target)) result.Add(new Binding(name, target.DeviceId, target));
            }
            else if (DeviceSubtypes.IsDeviceTerm(type) && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(StoredJsonString.Read(value), out var deviceId))
                result.Add(new Binding(name, deviceId, null));
        }
        return result;
    }

    private static bool IsProperty(string type) => PropertyTargets.TryReadArgument(type, out _);

    private static bool TryReadTarget(JsonElement value, [NotNullWhen(true)] out PropertyRef? target)
    {
        try { return PropertyTargets.TryRead(value, out target); }
        catch (InvalidOperationException)
        {
            target = null;
            return false;
        }
    }

    private static List<(string Name, string Type)> DeclaredTypes(string? parametersJson)
    {
        var declared = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(parametersJson)) return declared;
        try
        {
            using var document = JsonDocument.Parse(parametersJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return declared;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && ReadString(item, "name") is { Length: > 0 } parameter
                    && ReadString(item, "type") is { } parameterType)
                    declared.Add((parameter, parameterType));
            }
        }
        catch (JsonException) { return []; }
        return declared;
    }

    private static string? ReadString(JsonElement item, string property)
    {
        foreach (var candidate in item.EnumerateObject())
            if (StoredJsonString.Name(candidate) is { } name && name.Equals(property, StringComparison.OrdinalIgnoreCase) && candidate.Value.ValueKind == JsonValueKind.String)
                return StoredJsonString.Read(candidate.Value);
        return null;
    }

    private static Dictionary<string, JsonElement> ReadValues(string? valuesJson)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(valuesJson)) return values;
        try
        {
            using var document = JsonDocument.Parse(valuesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return values;
            foreach (var property in document.RootElement.EnumerateObject())
                if (StoredJsonString.Name(property) is { } name) values[name] = property.Value.Clone();
        }
        catch (JsonException) { }
        return values;
    }

    private static WorkflowDefinition? ReadDefinition(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson)) return null;
        try { return JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions); }
        catch (JsonException) { return null; }
    }
}
