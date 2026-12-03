using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolEchoBlockFactory : IWorkflowBlockFactory
{
    public const string Id = "pool-fixture.echo";

    public string BlockTypeId => Id;

    public string DisplayName => "Pool echo";

    public string Description => "Answers its text and its length.";

    public string Category => "Pool fixture";

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Text", "Text", PortValueType.String, true),
        new("Case", "Case", PortValueType.String, false, ["Upper", "Lower"]),
        new("Headers", "Headers", PortValueType.Of("Map<String,String>"), false) { SecretValues = true },
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Echoed", "Echoed", PortValueType.String, true),
        new("Length", "Length", PortValueType.Int, true),
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new("Suffix", "Suffix", ConfigFieldType.String, Required: false, DefaultValue: "!", Description: "Appended to the text"),
        new("Mode", "Mode", ConfigFieldType.Enum, Required: true, DefaultValue: "Plain", Description: null) { AllowedValues = ["Plain", "Loud"] },
    ];

    public bool IsIdempotent => true;

    public bool IsPrivileged => false;

    public string? Source => "pool-fixture";

    public IWorkflowBlockPlugin Create() => new PoolEchoBlock();
}

public sealed class PoolEchoBlock : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var text = inputs.TryGetValue("Text", out var value) ? value as string ?? string.Empty : string.Empty;
        return Task.FromResult<IReadOnlyDictionary<string, object?>>(
            new Dictionary<string, object?> { ["Echoed"] = text, ["Length"] = text.Length });
    }
}
