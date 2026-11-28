using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class GetPropertyBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var target = PropertyBlockTargets.ReadTarget(inputs);
        PropertyBlockTargets.ResolveKey(target);
        var state = await PropertyBlockTargets.ReadStateAsync(target, context, cancellationToken);

        if (!PropertyBlockTargets.TryReadValue(state, target.Key, out var value))
            throw new InvalidOperationException($"Device '{target.DeviceId}' holds no value for property '{target.Key}'.");

        return new Dictionary<string, object?>
        {
            [GetPropertyBlockFactory.ValueOutput] = PropertyBlockTargets.Output(context, GetPropertyBlockFactory.ValueOutput, value),
        };
    }
}

public sealed class GetPropertyBlockFactory : IWorkflowBlockFactory
{
    public const string ValueOutput = "Value";

    public string BlockTypeId => "GetProperty";
    public string DisplayName => "Get Property";
    public string Description => "Reads one canonical device property (e.g. sensor.temperature) from the device's current state.";
    public string Category => "Devices";
    public bool IsIdempotent => true;

    public IReadOnlyList<WorkflowTypeParameter> TypeParameters => [new(PropertyBlockTargets.TypeParameter)];

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition(PropertyBlockTargets.TargetInput, "Property", PortValueType.OfDeclaration(PropertyBlockTargets.TargetDeclaration), true),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition(ValueOutput, "Value", PortValueType.OfDeclaration("$T"), false),
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => [];

    public IWorkflowBlockPlugin Create() => new GetPropertyBlock();
}
