using System.Text.Json;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintBindings
{
    public static IReadOnlyList<BlueprintInputDefinition> ParseInputDefinitions(string blueprintId, string contentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            return BlueprintInputSchemaValidator.ValidateAndParse(blueprintId, doc.RootElement);
        }
        catch (InvalidBlueprintInputSchemaException)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    public static Dictionary<string, object?> ReadStored(string inputBindingsJson) =>
        Copy(JsonSerializer.Deserialize<Dictionary<string, object?>>(inputBindingsJson, BlueprintCacheBlobs.CaseInsensitiveJson));

    public static Dictionary<string, object?> Copy(IReadOnlyDictionary<string, object?>? source)
    {
        if (source == null) return new Dictionary<string, object?>();
        return source.ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    public static (Dictionary<string, object?> Retained, List<string> Dropped) RetainDeclared(
        IReadOnlyDictionary<string, object?> bindings, IReadOnlyList<BlueprintInputDefinition> inputDefinitions)
    {
        var declared = new HashSet<string>(inputDefinitions.Select(d => d.Name));
        return (
            bindings.Where(kv => declared.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value),
            bindings.Keys.Where(k => !declared.Contains(k)).ToList());
    }

    public static string Resolve(
        WorkflowExportDto export, IReadOnlyList<BlueprintInputDefinition> inputDefinitions, IReadOnlyDictionary<string, object?> bindings)
    {
        var workflowJson = export.DefinitionJson ?? "{}";
        var (remappedJson, _) = BlueprintGuidRemapper.Remap(workflowJson);
        return inputDefinitions.Count > 0
            ? BlueprintPlaceholderResolver.Resolve(remappedJson, bindings, inputDefinitions)
            : remappedJson;
    }

    public static List<BindingValidationError> SchemaErrors(
        IReadOnlyList<BlueprintInputDefinition> inputDefinitions, IReadOnlyDictionary<string, object?> bindings)
    {
        var errors = new List<BindingValidationError>();
        foreach (var inputDef in inputDefinitions)
        {
            bindings.TryGetValue(inputDef.Name, out var val);
            var err = BlueprintInputSchemaValidator.ValidateBindingValue(inputDef, val);
            if (err != null)
                errors.Add(new BindingValidationError(inputDef.Name, err));
        }
        return errors;
    }

    public static void EnsureSchemaValid(
        string blueprintId, IReadOnlyList<BlueprintInputDefinition> inputDefinitions, IReadOnlyDictionary<string, object?> bindings)
    {
        var errors = SchemaErrors(inputDefinitions, bindings);
        if (errors.Count > 0)
            throw new BlueprintInputBindingValidationException(blueprintId, errors);
    }

    public static (IReadOnlyDictionary<string, string>? Devices, IReadOnlyDictionary<string, string>? Rooms)
        BuildLocalReferenceMappings(
            IReadOnlyList<BlueprintInputDefinition> inputDefinitions,
            IReadOnlyDictionary<string, object?> bindings)
    {
        var devices = new Dictionary<string, string>();
        var rooms = new Dictionary<string, string>();

        foreach (var input in inputDefinitions)
        {
            if (!bindings.TryGetValue(input.Name, out var bound) || bound == null)
                continue;

            var raw = bound is JsonElement { ValueKind: JsonValueKind.String } el ? el.GetString() : bound as string;
            if (string.IsNullOrWhiteSpace(raw) || !Guid.TryParse(raw, out var id))
                continue;

            var canonical = id.ToString("D");
            switch (input.Selector)
            {
                case DeviceSelector:
                    devices[canonical] = canonical;
                    break;
                case RoomSelector:
                    rooms[canonical] = canonical;
                    break;
            }
        }

        return (devices.Count > 0 ? devices : null, rooms.Count > 0 ? rooms : null);
    }
}
