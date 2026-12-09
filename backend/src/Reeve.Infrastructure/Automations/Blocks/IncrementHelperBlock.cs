using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Helpers;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class IncrementHelperBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        if (!inputs.TryGetValue("HelperId", out var helperIdObj) || helperIdObj == null)
            throw new ArgumentException("HelperId is required.");
        if (helperIdObj is not string helperIdText || !Guid.TryParse(helperIdText, out var helperId))
            throw new ArgumentException("HelperId must be a string representation of a Guid.");

        long delta = 1;
        if (inputs.TryGetValue("Delta", out var deltaObj) && deltaObj != null)
            delta = deltaObj is long l ? l : throw new ArgumentException("Delta must be an Int (long).");

        var service = context.Services.GetRequiredService<IHelperService>();
        var result = await service.IncrementAsync(helperId, delta, cancellationToken);

        return new Dictionary<string, object?>
        {
            ["HelperId"] = result.Id.ToString("D", CultureInfo.InvariantCulture),
            ["ValueJson"] = result.ValueJson,
        };
    }
}

public sealed class IncrementHelperBlockFactory : IWorkflowBlockFactory
{
    private const string DeltaField = "Delta";

    public string BlockTypeId => "IncrementHelper";
    public string DisplayName => "Increment Helper";
    public string Description => "Increments a Counter helper by an integer delta (defaults to 1).";
    public string Category => "Helpers";
    public bool IsIdempotent => false;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => new[]
    {
        new BlockPortDefinition("HelperId", "Helper ID", PortValueType.String, true),
        new BlockPortDefinition(DeltaField, DeltaField, PortValueType.Int, false),
    };

    public IReadOnlyCollection<BlockPortDefinition> Outputs => new[]
    {
        new BlockPortDefinition("HelperId", "Helper ID", PortValueType.String, false),
        new BlockPortDefinition("ValueJson", "Value (JSON)", PortValueType.String, false),
    };

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => new[]
    {
        new BlockConfigFieldDefinition("HelperId", "Helper", ConfigFieldType.String, Required: false,
            Description: "Counter helper to increment."),
        new BlockConfigFieldDefinition(DeltaField, DeltaField, ConfigFieldType.Int, Required: false, DefaultValue: "1",
            Description: "How much to add to the counter (negative to subtract)."),
    };

    public IWorkflowBlockPlugin Create() => new IncrementHelperBlock();
}
