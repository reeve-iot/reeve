using System.Text.Json;
using System.Text.RegularExpressions;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Blueprints;

public static partial class BlueprintInputSchemaValidator
{
    [GeneratedRegex(@"^\d{2}:\d{2}$")]
    private static partial Regex TimeRegex { get; }

    public static IReadOnlyList<BlueprintInputDefinition> ValidateAndParse(
        string blueprintId,
        JsonElement rootElement)
    {
        if (!rootElement.TryGetProperty("inputs", out var inputsEl))
            return [];

        if (inputsEl.ValueKind == JsonValueKind.Null)
            return [];

        if (inputsEl.ValueKind != JsonValueKind.Array)
            throw new InvalidBlueprintInputSchemaException(blueprintId, "inputs", "must be an array");

        var inputs = new List<BlueprintInputDefinition>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;

        foreach (var inputEl in inputsEl.EnumerateArray())
        {
            var input = ParseAndCheckInput(blueprintId, inputEl, index, names);

            ValidateSelector(blueprintId, input.Name, input.Selector, inputs);

            inputs.Add(input);
            index++;
        }

        AssignRequiredCapabilityKinds(blueprintId, rootElement, inputs);

        return inputs.AsReadOnly();
    }

    private static BlueprintInputDefinition ParseAndCheckInput(
        string blueprintId,
        JsonElement inputEl,
        int index,
        HashSet<string> names)
    {
        BlueprintInputDefinition? input;
        try
        {
            input = ParseInputDefinition(inputEl);
            if (input != null) ValidateDefault(blueprintId, input);
        }
        catch (InvalidBlueprintInputSchemaException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{index}]",
                $"failed to parse: {ex.Message}");
        }

        if (input == null)
            throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{index}]", "is null");

        if (string.IsNullOrWhiteSpace(input.Name))
            throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{index}].name", "is required");

        if (string.IsNullOrWhiteSpace(input.Label))
            throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{index}].label", "is required");

        if (input.Selector == null)
            throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{index}].selector", "is required");

        if (input.VisibleIf != null)
            throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{index}].visibleIf",
                "conditional inputs are not supported in v1; remove visibleIf");

        if (!names.Add(input.Name))
            throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{index}].name",
                $"duplicate name '{input.Name}'");

        return input;
    }

    [GeneratedRegex(@"^\{\{\s*input\.([A-Za-z0-9_]+)\s*\}\}$")]
    private static partial Regex InputPlaceholderRegex { get; }

    private static void AssignRequiredCapabilityKinds(string blueprintId, JsonElement rootElement, IReadOnlyList<BlueprintInputDefinition> inputs)
    {
        if (inputs.All(i => i.Selector is not CapabilitySelector))
            return;

        if (!rootElement.TryGetProperty("definitionJson", out var defEl) || defEl.ValueKind != JsonValueKind.String)
            return;

        var defJson = defEl.GetString();
        if (string.IsNullOrWhiteSpace(defJson))
            return;

        JsonDocument definition;
        try
        {
            definition = JsonDocument.Parse(defJson);
        }
        catch
        {
            return;
        }

        using (definition)
        {
            AssignFromDefinition(blueprintId, definition.RootElement, inputs);
        }
    }

    private static void AssignFromDefinition(string blueprintId, JsonElement definitionRoot, IReadOnlyList<BlueprintInputDefinition> inputs)
    {
        if (!definitionRoot.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            return;

        var targetKeys = TargetKeyPlaceholders(definitionRoot);
        var requiredKinds = new Dictionary<string, (IReadOnlyList<CapabilityKind> Kinds, string? DeviceText)>(StringComparer.Ordinal);

        foreach (var node in nodes.EnumerateArray())
        {
            if (ReadConsumer(node, targetKeys) is { } consumer)
                requiredKinds.TryAdd(consumer.InputName, (consumer.Kinds, consumer.DeviceText));
        }

        if (requiredKinds.Count == 0)
            return;

        foreach (var input in inputs)
        {
            if (input.Selector is not CapabilitySelector capSel || !requiredKinds.TryGetValue(input.Name, out var consumer))
                continue;
            if (consumer.DeviceText is { } deviceText && PlaceholderInput(deviceText) != capSel.DeviceInputName)
                throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{input.Name}].selector.deviceInputName",
                    $"is '{capSel.DeviceInputName}', but the Target that takes this key has deviceId '{deviceText}'");
            capSel.RequiredCapabilityKinds = consumer.Kinds;
        }
    }

    private static (string InputName, IReadOnlyList<CapabilityKind> Kinds, string? DeviceText)? ReadConsumer(
        JsonElement node, IReadOnlyDictionary<string, (string KeyInput, string DeviceText)> targetKeys)
    {
        if (node.ValueKind != JsonValueKind.Object
            || !node.TryGetProperty("blockTypeId", out var blockTypeEl) || blockTypeEl.ValueKind != JsonValueKind.String)
            return null;

        var blockTypeId = blockTypeEl.GetString()!;
        if (blockTypeId == "SetDeviceState")
        {
            if (!node.TryGetProperty("configuration", out var cfg) || cfg.ValueKind != JsonValueKind.Object
                || !cfg.TryGetProperty("CanonicalCapabilityKey", out var keyEl) || keyEl.ValueKind != JsonValueKind.String)
                return null;

            return PlaceholderInput(keyEl.GetString()) is { } inputName ? (inputName, [ReadNodeKind(cfg)], null) : null;
        }

        if (!node.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String
            || !targetKeys.TryGetValue(idEl.GetString()!, out var targetInput))
            return null;

        var term = blockTypeId switch
        {
            "AdjustProperty" => PropertyTargets.NumberTerm,
            "SetProperty" or "GetProperty" or "WaitForProperty" => TypeArgumentT(node),
            _ => null,
        };
        if (term is null)
            return null;
        CapabilityKind[] kinds = [.. Enum.GetValues<CapabilityKind>().Where(k => PropertyTargets.TermOf(k) == term)];
        return kinds.Length > 0 ? (targetInput.KeyInput, kinds, targetInput.DeviceText) : null;
    }

    private static string? TypeArgumentT(JsonElement node) =>
        node.TryGetProperty("typeArguments", out var typeArgs) && typeArgs.ValueKind == JsonValueKind.Object
        && typeArgs.TryGetProperty("T", out var term) && term.ValueKind == JsonValueKind.String
            ? term.GetString()
            : null;

    private static Dictionary<string, (string KeyInput, string DeviceText)> TargetKeyPlaceholders(JsonElement definition)
    {
        var keys = new Dictionary<string, (string KeyInput, string DeviceText)>(StringComparer.Ordinal);
        if (!definition.TryGetProperty("edges", out var edges) || edges.ValueKind != JsonValueKind.Array)
            return keys;

        foreach (var edge in edges.EnumerateArray())
        {
            if (edge.ValueKind != JsonValueKind.Object
                || !edge.TryGetProperty("targetNodeId", out var targetEl) || targetEl.ValueKind != JsonValueKind.String
                || !edge.TryGetProperty("mappings", out var mappings) || mappings.ValueKind != JsonValueKind.Object
                || !mappings.TryGetProperty("Target", out var mapping) || mapping.ValueKind != JsonValueKind.Object
                || !mapping.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String
                || typeEl.GetString() != "literal"
                || !mapping.TryGetProperty("literalValue", out var literal) || literal.ValueKind != JsonValueKind.Object
                || !literal.TryGetProperty("key", out var keyEl) || keyEl.ValueKind != JsonValueKind.String)
                continue;

            if (PlaceholderInput(keyEl.GetString()) is { } inputName)
                keys.TryAdd(targetEl.GetString()!, (inputName,
                    literal.TryGetProperty("deviceId", out var deviceEl) && deviceEl.ValueKind == JsonValueKind.String ? deviceEl.GetString()! : ""));
        }

        return keys;
    }

    private static string? PlaceholderInput(string? value)
    {
        var match = InputPlaceholderRegex.Match(value ?? string.Empty);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static CapabilityKind ReadNodeKind(JsonElement configuration)
    {
        if (!configuration.TryGetProperty("Kind", out var kindEl))
            return CapabilityKind.Toggle;

        switch (kindEl.ValueKind)
        {
            case JsonValueKind.Number when kindEl.TryGetInt32(out var ordinal) && Enum.IsDefined(typeof(CapabilityKind), ordinal):
                return (CapabilityKind)ordinal;
            case JsonValueKind.String:
                var raw = kindEl.GetString();
                if (int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var strOrdinal) && Enum.IsDefined(typeof(CapabilityKind), strOrdinal))
                    return (CapabilityKind)strOrdinal;
                if (Enum.TryParse<CapabilityKind>(raw, ignoreCase: true, out var named))
                    return named;
                return CapabilityKind.Toggle;
            default:
                return CapabilityKind.Toggle;
        }
    }

    private static void ValidateSelector(
        string blueprintId,
        string inputName,
        SelectorBase selector,
        IReadOnlyList<BlueprintInputDefinition> priorInputs)
    {
        switch (selector)
        {
            case DeviceSelector:
                break;

            case CapabilitySelector capSel:
                if (string.IsNullOrWhiteSpace(capSel.DeviceInputName))
                    throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{inputName}].selector.deviceInputName",
                        "is required for capability selector");

                var deviceInput = priorInputs.FirstOrDefault(i => i.Name == capSel.DeviceInputName);
                if (deviceInput == null)
                    throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{inputName}].selector.deviceInputName",
                        $"references '{capSel.DeviceInputName}' which is not a prior input name (capability selector must reference a preceding device input)");

                if (deviceInput.Selector is not DeviceSelector)
                    throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{inputName}].selector.deviceInputName",
                        $"'{capSel.DeviceInputName}' is not a device selector");

                break;

            case RoomSelector:
            case NumberSelector:
            case TimeRangeSelector:
            case BooleanSelector:
                break;

            default:
                throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{inputName}].selector.type",
                    $"unknown selector type '{selector.Type}'");
        }
    }

    private static void ValidateDefault(string blueprintId, BlueprintInputDefinition input)
    {
        if (input.Default == null) return;

        var error = ValidateBindingValue(input, input.Default as JsonElement? ?? BlueprintJsonValue.ToElement(input.Default));
        if (error != null)
            throw new InvalidBlueprintInputSchemaException(blueprintId, $"inputs[{input.Name}].default",
                $"does not match the '{input.Selector.Type}' selector ({error})");
    }

    private static TimeRangeValue? ParseTimeRangeDefault(JsonElement def)
    {
        if (def.TryGetProperty("start", out var start) && start.ValueKind == JsonValueKind.String &&
            def.TryGetProperty("end", out var end) && end.ValueKind == JsonValueKind.String)
            return new TimeRangeValue(start.GetString()!, end.GetString()!);
        return null;
    }

    private static BlueprintInputDefinition ParseInputDefinition(JsonElement el)
    {
        string? name = el.TryGetProperty("name", out var n) ? n.GetString() : null;
        string? label = el.TryGetProperty("label", out var l) ? l.GetString() : null;
        string? description = el.TryGetProperty("description", out var d) ? d.GetString() : null;

        bool required = true;
        if (el.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.False)
            required = false;

        var defaultVal = ParseDefaultValue(el);

        SelectorBase? selector = null;
        if (el.TryGetProperty("selector", out var sel))
            selector = ParseSelector(sel);

        object? visibleIf = el.TryGetProperty("visibleIf", out var vi) &&
                            vi.ValueKind != JsonValueKind.Null
                            ? vi.GetRawText()
                            : null;

        return new BlueprintInputDefinition
        {
            Name = name!,
            Label = label!,
            Description = description,
            Required = required,
            Default = defaultVal,
            Selector = selector!,
            VisibleIf = visibleIf
        };
    }

    private static object? ParseDefaultValue(JsonElement el)
    {
        object? defaultVal = null;
        if (el.TryGetProperty("default", out var def))
        {
            defaultVal = def.ValueKind switch
            {
                JsonValueKind.True => (object?)true,
                JsonValueKind.False => false,
                JsonValueKind.Number => def.TryGetDouble(out var dbl) ? dbl : def.Clone(),
                JsonValueKind.String => def.GetString(),
                JsonValueKind.Object => ParseTimeRangeDefault(def) ?? (object)def.Clone(),
                JsonValueKind.Array => def.Clone(),
                JsonValueKind.Null => null,
                _ => null
            };
        }

        return defaultVal;
    }

    private static DeviceSelector ParseDeviceSelector(JsonElement el) => new()
    {
        Capability = el.TryGetProperty("capability", out var cap) ? cap.GetString() : null,
        DeviceType = el.TryGetProperty("deviceType", out var dt) ? dt.GetString() : null
    };

    private static NumberSelector ParseNumberSelector(JsonElement el) => new()
    {
        Min = el.TryGetProperty("min", out var min) && min.TryGetDouble(out var minD) ? minD : null,
        Max = el.TryGetProperty("max", out var max) && max.TryGetDouble(out var maxD) ? maxD : null,
        Step = el.TryGetProperty("step", out var step) && step.TryGetDouble(out var stepD) ? stepD : null,
        Unit = el.TryGetProperty("unit", out var unit) ? unit.GetString() : null
    };

    private static SelectorBase ParseSelector(JsonElement el)
    {
        string? type = null;
        if (el.TryGetProperty("type", out var typeEl))
            type = typeEl.GetString();

        return type switch
        {
            "device" => ParseDeviceSelector(el),
            "capability" => new CapabilitySelector
            {
                DeviceInputName = el.TryGetProperty("deviceInputName", out var din)
                    ? din.GetString()!
                    : null!
            },
            "room" => new RoomSelector(),
            "number" => ParseNumberSelector(el),
            "time_range" => new TimeRangeSelector(),
            "boolean" => new BooleanSelector(),
            _ => throw new JsonException(
                $"Unknown selector type discriminator: '{type ?? "(null)"}'. " +
                "Expected one of: device, capability, room, number, time_range, boolean.")
        };
    }

    public static string? ValidateBindingValue(BlueprintInputDefinition input, object? value)
    {
        if (value == null)
        {
            if (input.Required && input.Default == null)
                return "input.required";
            return null;
        }

        switch (input.Selector)
        {
            case NumberSelector numSel:
                return ValidateNumberValue(numSel, value);
            case TimeRangeSelector:
                return ValidateTimeRangeValue(value);
            case BooleanSelector:
            {
                if (value is JsonElement je && je.ValueKind != JsonValueKind.True && je.ValueKind != JsonValueKind.False)
                    return "boolean.invalid";
                break;
            }
            case DeviceSelector:
            case CapabilitySelector:
            case RoomSelector:
            {
                if (value is JsonElement { ValueKind: not JsonValueKind.String })
                    return "value.empty";
                var str = value is JsonElement je2 ? je2.GetString() : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
                if (string.IsNullOrWhiteSpace(str))
                    return "value.empty";
                break;
            }
        }

        return null;
    }

    private static string? ValidateNumberValue(NumberSelector numSel, object value)
    {
        double dval;
        if (value is JsonElement je)
        {
            if (je.ValueKind != JsonValueKind.Number || !je.TryGetDouble(out dval))
                return "number.invalid";
        }
        else if (!double.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Any,
                     System.Globalization.CultureInfo.InvariantCulture, out dval))
            return "number.invalid";

        if (numSel.Min.HasValue && dval < numSel.Min.Value)
            return "number.below_min";
        if (numSel.Max.HasValue && dval > numSel.Max.Value)
            return "number.above_max";

        if (numSel.Step.HasValue && numSel.Step.Value > 0)
        {
            var offset = dval - (numSel.Min ?? 0d);
            var remainder = Math.IEEERemainder(offset, numSel.Step.Value);
            if (Math.Abs(remainder) > 1e-9)
                return "number.step_misaligned";
        }

        return null;
    }

    private static string? ValidateTimeRangeValue(object value)
    {
        string? start = null, end = null;
        if (value is JsonElement je)
        {
            if (je.ValueKind != JsonValueKind.Object)
                return "time_range.invalid_start";
            if (je.TryGetProperty("start", out var s) && s.ValueKind == JsonValueKind.String) start = s.GetString();
            if (je.TryGetProperty("end", out var e) && e.ValueKind == JsonValueKind.String) end = e.GetString();
        }
        else if (value is TimeRangeValue trv)
        {
            start = trv.Start;
            end = trv.End;
        }

        if (string.IsNullOrWhiteSpace(start) || !TimeRegex.IsMatch(start))
            return "time_range.invalid_start";
        if (string.IsNullOrWhiteSpace(end) || !TimeRegex.IsMatch(end))
            return "time_range.invalid_end";

        var startMinutes = int.Parse(start[..2], System.Globalization.CultureInfo.InvariantCulture) * 60
                           + int.Parse(start[3..], System.Globalization.CultureInfo.InvariantCulture);
        var endMinutes = int.Parse(end[..2], System.Globalization.CultureInfo.InvariantCulture) * 60
                         + int.Parse(end[3..], System.Globalization.CultureInfo.InvariantCulture);
        if (startMinutes > endMinutes)
            return "time_range.start_after_end";

        return null;
    }
}
