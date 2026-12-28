using System.Globalization;
using System.Text.Json;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class SetPropertyBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var target = PropertyBlockTargets.ReadTarget(inputs);
        var entry = PropertyBlockTargets.ResolveKey(target);
        inputs.TryGetValue(SetPropertyBlockFactory.ValueInput, out var value);
        var command = CommandValue(entry, value);

        var deviceType = await PropertyBlockTargets.ReadDeviceTypeAsync(target, context, cancellationToken);
        var result = await PropertyBlockTargets.SendAsync(target, deviceType, command, context, cancellationToken);

        return new Dictionary<string, object?>
        {
            ["Status"] = result.Status,
            ["CommandLogId"] = result.CommandLogId.ToString("D", CultureInfo.InvariantCulture),
        };
    }

    internal static DeviceCommandValue? TryReadDomainValue(string key, JsonElement literal)
    {
        if (!PropertyTargets.TryResolveKey(key, out var entry))
            return null;
        try
        {
            return (entry.Kind, literal.ValueKind) switch
            {
                (CapabilityKind.Number, JsonValueKind.Number) when literal.TryGetDouble(out var number) && double.IsFinite(number)
                    => DeviceCommandValue.Number(key, number),
                (CapabilityKind.Enum, JsonValueKind.String) when literal.GetString() is { } token && !string.IsNullOrWhiteSpace(token)
                    && !ExpressionSource.IsExpression(token) => DeviceCommandValue.Enum(key, token),
                (CapabilityKind.TokenSet, JsonValueKind.Array) when Tokens(literal) is { } tokens => DeviceCommandValue.TokenSet(key, tokens),
                _ => null,
            };
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static List<string>? Tokens(JsonElement array)
    {
        var tokens = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } token || ExpressionSource.IsExpression(token))
                return null;
            tokens.Add(token);
        }

        return tokens;
    }

    private static DeviceCommandValue CommandValue(PropertyKeyEntry entry, object? value) => (entry.Kind, value) switch
    {
        (CapabilityKind.Toggle, bool toggle) => DeviceCommandValue.Toggle(entry.Key, toggle),
        (CapabilityKind.Number, double number) => DeviceCommandValue.Number(entry.Key, number),
        (CapabilityKind.Enum, string token) => DeviceCommandValue.Enum(entry.Key, token),
        (CapabilityKind.Text, string text) => DeviceCommandValue.Text(entry.Key, text),
        (CapabilityKind.OpenEnum, string text) => DeviceCommandValue.OpenEnum(entry.Key, text),
        (CapabilityKind.TokenSet, IReadOnlyList<string> tokens) => DeviceCommandValue.TokenSet(entry.Key, [.. tokens]),
        _ => throw new ArgumentException(
            $"Input '{SetPropertyBlockFactory.ValueInput}' must be a {entry.Term} for property '{entry.Key}', not {value?.GetType().Name ?? "null"}."),
    };
}

public sealed class SetPropertyBlockFactory : IWorkflowBlockFactory
{
    public const string ValueInput = "Value";

    public string BlockTypeId => "SetProperty";
    public string DisplayName => "Set Property";
    public string Description => "Sends a canonical command that sets one device property (e.g. light.isOn = true).";
    public string Category => "Devices";
    public bool IsIdempotent => true;

    public IReadOnlyList<WorkflowTypeParameter> TypeParameters => [new(PropertyBlockTargets.TypeParameter)];

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition(PropertyBlockTargets.TargetInput, "Property", PortValueType.OfDeclaration(PropertyBlockTargets.TargetDeclaration), true),
        new BlockPortDefinition(ValueInput, "Value", PortValueType.OfDeclaration("$T"), true),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition("Status", "Status", PortValueType.String, false),
        new BlockPortDefinition("CommandLogId", "Command Log ID", PortValueType.String, false),
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => [];

    public IWorkflowBlockPlugin Create() => new SetPropertyBlock();
}
