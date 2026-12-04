using System.Globalization;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Protocol.Plugins.Declarations;

public static class PluginDeclarationRules
{
    public const int MaxBlocks = 256;
    public const int MaxTriggers = 64;
    public const int MaxAlertSubscribers = 64;
    public const int MaxListEntries = 256;

    public static string? Refusal(PluginDeclaration declaration)
    {
        var root = PluginDeclarationSchema.Member;
        if (declaration.Factory is { } factory)
        {
            var refusal = Factory(factory, root + ".factory");
            if (refusal is not null)
            {
                return refusal;
            }
        }

        if (declaration.Parts is null)
        {
            return $"{root}.parts is null.";
        }

        var parts = root + ".parts";
        return List(declaration.Parts.Blocks, parts + ".blocks", MaxBlocks, Block)
            ?? List(declaration.Parts.Triggers, parts + ".triggers", MaxTriggers, Trigger)
            ?? List(declaration.Parts.AlertSubscribers, parts + ".alertSubscribers", MaxAlertSubscribers, (subscriber, path) => Text(subscriber.TypeName, path + ".typeName"));
    }

    private static string? Factory(PluginFactoryDescriptor factory, string path) =>
        Text(factory.DisplayName, path + ".displayName")
        ?? Text(factory.Description, path + ".description")
        ?? List(factory.ConfigurationSchema, path + ".configurationSchema", MaxListEntries, ConfigField)
        ?? List(factory.DiscoveryMatchers, path + ".discoveryMatchers", MaxListEntries, Matcher)
        ?? Texts(factory.RequestedPermissions, path + ".requestedPermissions")
        ?? Texts(factory.RequestedDeviceTypes, path + ".requestedDeviceTypes")
        ?? Texts(factory.RequestedHosts, path + ".requestedHosts");

    private static string? Block(BlockTypeDescriptor block, string path) =>
        Text(block.BlockTypeId, path + ".blockTypeId")
        ?? Text(block.DisplayName, path + ".displayName")
        ?? Text(block.Description, path + ".description")
        ?? Text(block.Category, path + ".category")
        ?? List(block.Inputs, path + ".inputs", MaxListEntries, Port)
        ?? List(block.Outputs, path + ".outputs", MaxListEntries, Port)
        ?? List(block.ConfigurationSchema, path + ".configurationSchema", MaxListEntries, BlockField)
        ?? Text(block.Source, path + ".source")
        ?? List(block.TypeParameters, path + ".typeParameters", MaxListEntries, TypeParameter)
        ?? List(block.SubCanvases, path + ".subCanvases", MaxListEntries, SubCanvas)
        ?? Text(block.RunsWorkflowFrom, path + ".runsWorkflowFrom");

    private static string? Trigger(TriggerTypeDescriptor trigger, string path) =>
        Text(trigger.TriggerTypeId, path + ".triggerTypeId")
        ?? Text(trigger.DisplayName, path + ".displayName")
        ?? Text(trigger.Description, path + ".description")
        ?? List(trigger.ConfigurationSchema, path + ".configurationSchema", MaxListEntries, ConfigField)
        ?? List(trigger.FirePayloadSchema, path + ".firePayloadSchema", MaxListEntries, PayloadField);

    private static string? Port(BlockPortDescriptor port, string path) =>
        Text(port.Name, path + ".name")
        ?? Text(port.DisplayName, path + ".displayName")
        ?? Text(port.Type, path + ".type")
        ?? OptionalTexts(port.AllowedValues, path + ".allowedValues")
        ?? List(port.ScopeVariables, path + ".scopeVariables", MaxListEntries, ScopeVariable);

    private static string? ScopeVariable(BlockScopeVariableDescriptor variable, string path) =>
        Text(variable.Name, path + ".name") ?? Text(variable.Type, path + ".type");

    private static string? BlockField(BlockConfigFieldDescriptor field, string path) =>
        Text(field.Name, path + ".name")
        ?? Text(field.Label, path + ".label")
        ?? Text(field.DefaultValue, path + ".defaultValue")
        ?? Text(field.Description, path + ".description")
        ?? OptionalTexts(field.AllowedValues, path + ".allowedValues");

    private static string? TypeParameter(BlockTypeParameterDescriptor parameter, string path) =>
        Text(parameter.Name, path + ".name") ?? Texts(parameter.Constraints, path + ".constraints");

    private static string? SubCanvas(BlockSubCanvasDescriptor canvas, string path) =>
        Text(canvas.Name, path + ".name")
        ?? List(canvas.Inputs, path + ".inputs", MaxListEntries, Port)
        ?? List(canvas.Outputs, path + ".outputs", MaxListEntries, Port);

    private static string? PayloadField(TriggerPayloadFieldDescriptor field, string path) =>
        Text(field.Name, path + ".name") ?? Text(field.Type, path + ".type") ?? Text(field.Description, path + ".description");

    private static string? ConfigField(PluginConfigField field, string path) =>
        Text(field.Name, path + ".name")
        ?? Text(field.Label, path + ".label")
        ?? Text(field.DefaultValue, path + ".defaultValue")
        ?? Text(field.Description, path + ".description")
        ?? (field.Options is null ? null : List(field.Options, path + ".options", MaxListEntries, Option));

    private static string? Option(PluginConfigFieldOption option, string path) =>
        Text(option.Value, path + ".value") ?? Text(option.Label, path + ".label");

    private static string? Matcher(PluginDiscoveryMatcher matcher, string path) =>
        Text(matcher.Type, path + ".type")
        ?? Map(matcher.Criteria, path + ".criteria")
        ?? (matcher.Prefill is null ? null : Map(matcher.Prefill, path + ".prefill"));

    private static string? List<T>(IReadOnlyList<T>? list, string path, int bound, Func<T, string, string?> element)
    {
        if (list is null)
        {
            return $"{path} is null.";
        }

        if (list.Count > bound)
        {
            return $"{path} has more than {bound.ToString(CultureInfo.InvariantCulture)} entries.";
        }

        for (var index = 0; index < list.Count; index++)
        {
            var entryPath = path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";
            if (list[index] is not { } entry)
            {
                return $"{entryPath} is null.";
            }

            var refusal = element(entry, entryPath);
            if (refusal is not null)
            {
                return refusal;
            }
        }

        return null;
    }

    private static string? Texts(IReadOnlyList<string>? list, string path) =>
        List(list, path, MaxListEntries, (text, entryPath) => Text(text, entryPath));

    private static string? OptionalTexts(IReadOnlyList<string>? list, string path) =>
        list is null ? null : Texts(list, path);

    private static string? Map(IReadOnlyDictionary<string, string>? map, string path)
    {
        if (map is null)
        {
            return $"{path} is null.";
        }

        if (map.Count > MaxListEntries)
        {
            return $"{path} has more than {MaxListEntries.ToString(CultureInfo.InvariantCulture)} entries.";
        }

        foreach (var (key, value) in map)
        {
            if (value is null)
            {
                return $"{path} holds a null value.";
            }

            var refusal = Text(key, path) ?? Text(value, path);
            if (refusal is not null)
            {
                return refusal;
            }
        }

        return null;
    }

    private static string? Text(string? text, string path) =>
        text is { Length: > PoolCallLimits.MaxErrorMessageLength }
            ? $"{path} is longer than {PoolCallLimits.MaxErrorMessageLength.ToString(CultureInfo.InvariantCulture)} characters."
            : null;
}
