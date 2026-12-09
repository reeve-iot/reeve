using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Helpers;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class SetHelperValueBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        if (!inputs.TryGetValue(SetHelperValueBlockFactory.HelperIdField, out var helperIdObj)
            || helperIdObj is not string helperIdText
            || !Guid.TryParse(helperIdText, out var helperId))
            throw new ArgumentException("The HelperId field must name a helper by its id.");

        if (!inputs.TryGetValue("Value", out var valueObj))
            throw new ArgumentException("Value is required.");

        var service = context.Services.GetRequiredService<IHelperService>();
        var result = await service.SetValueAsync(helperId, ToJson(valueObj), cancellationToken);

        return new Dictionary<string, object?>
        {
            ["HelperId"] = result.Id.ToString("D", CultureInfo.InvariantCulture),
            ["ValueJson"] = result.ValueJson,
        };
    }

    private static string ToJson(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        JsonElement je => je.GetRawText(),
        _ => JsonSerializer.Serialize(value),
    };
}

public sealed class SetHelperValueBlockFactory : IWorkflowBlockFactory
{
    private const string ValueField = "Value";

    public string BlockTypeId => "SetHelperValue";
    public string DisplayName => "Set Helper Value";
    public string Description => "Writes a value to a helper.";
    public string Category => "Helpers";
    public bool IsIdempotent => true;

    public const string HelperIdField = "HelperId";

    public const string ValueTypeParameter = "T";

    public IReadOnlyList<WorkflowTypeParameter> TypeParameters => [new(ValueTypeParameter)];

    public IReadOnlyCollection<BlockPortDefinition> Inputs => new[]
    {
        new BlockPortDefinition(ValueField, ValueField, PortValueType.OfDeclaration("$T"), true),
    };

    public IReadOnlyCollection<BlockPortDefinition> Outputs => new[]
    {
        new BlockPortDefinition("HelperId", "Helper ID", PortValueType.String, false),
        new BlockPortDefinition("ValueJson", "Value (JSON)", PortValueType.String, false),
    };

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => new[]
    {
        new BlockConfigFieldDefinition(HelperIdField, "Helper", ConfigFieldType.String, Required: true,
            Description: "Helper to write to."),
        new BlockConfigFieldDefinition(ValueField, ValueField, ConfigFieldType.String, Required: false,
            Description: "The value to write — a literal, or an expression."),
    };

    public IWorkflowBlockPlugin Create() => new SetHelperValueBlock();
}
