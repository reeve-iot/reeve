using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolDescribedOnlyBlockFactory : IWorkflowBlockFactory
{
    public const string Id = "pool-fixture.described-only";

    public string BlockTypeId => Id;

    public string DisplayName => "Described only";

    public string Description => "Sets every member the description carries.";

    public string Category => "Pool fixture";

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Items", "Items", PortValueType.OfDeclaration("Collection<$T>"), true),
        new("Filter", "Filter", PortValueType.OfDeclaration("Expression<Boolean>"), false)
        {
            ScopeVariables = [new ExpressionScopeVariable("item", "$T")],
        },
        new("Headers", "Headers", PortValueType.Of("Map<String,String>"), false) { SecretValues = true },
        new("Mode", "Mode", PortValueType.String, false, ["One", "Two"]),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [new("Result", "Result", PortValueType.OfDeclaration("$T"), false)];

    public bool HasDynamicPorts => true;

    public bool SupportsDeclaredOutputs => true;

    public bool DeclaredOutputsCollect => true;

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new("Limit", "Limit", ConfigFieldType.Int, Required: true, DefaultValue: "3", Description: "How many"),
    ];

    public IReadOnlyCollection<string> SubCanvasNames => ["Body"];

    public bool IsIdempotent => true;

    public bool OnlyDrivesItsSubCanvases => true;

    public bool CanSuspend => true;

    public bool IsPrivileged => true;

    public IReadOnlyList<WorkflowTypeParameter> TypeParameters => [new("T", ["Comparable"])];

    public string? Source => "pool-fixture-source";

    public bool PortsAreResolvedElsewhere => true;

    public string? RunsWorkflowFrom => "Workflow";

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasInputs(string subCanvasName) =>
        [new("Entry", "Entry", PortValueType.OfDeclaration("$T"), true)];

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) =>
        [new("Exit", "Exit", PortValueType.Boolean, false)];

    public IWorkflowBlockPlugin Create() => throw new NotSupportedException("The block is only described.");
}
