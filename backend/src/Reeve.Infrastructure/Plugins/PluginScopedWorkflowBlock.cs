using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins;

internal interface IPluginScopedBlockFactory : IWorkflowBlockFactory
{
    string OwnerPluginTypeId { get; }

    PluginManifestPermissions RequestedFallback { get; }
}

internal sealed class PluginScopedWorkflowBlockFactory(
    IWorkflowBlockFactory inner,
    string ownerPluginTypeId,
    PluginManifestPermissions requestedFallback,
    string source) : IPluginScopedBlockFactory
{
    public string OwnerPluginTypeId { get; } = ownerPluginTypeId;
    public PluginManifestPermissions RequestedFallback { get; } = requestedFallback;

    public string BlockTypeId => inner.BlockTypeId;
    public string DisplayName => inner.DisplayName;
    public string Description => inner.Description;
    public string Category => inner.Category;
    public IReadOnlyCollection<BlockPortDefinition> Inputs => inner.Inputs;
    public IReadOnlyCollection<BlockPortDefinition> Outputs => inner.Outputs;
    public bool HasDynamicPorts => inner.HasDynamicPorts;
    public bool SupportsDeclaredOutputs => inner.SupportsDeclaredOutputs;
    public bool DeclaredOutputsCollect => inner.DeclaredOutputsCollect;
    public IReadOnlyList<WorkflowTypeParameter> TypeParameters => inner.TypeParameters;
    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => inner.ConfigurationSchema;
    public IReadOnlyCollection<string> SubCanvasNames => inner.SubCanvasNames;
    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasInputs(string subCanvasName) => inner.GetSubCanvasInputs(subCanvasName);
    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) => inner.GetSubCanvasOutputs(subCanvasName);
    public bool IsIdempotent => inner.IsIdempotent;
    public bool OnlyDrivesItsSubCanvases => inner.OnlyDrivesItsSubCanvases;
    public bool CanSuspend => inner.CanSuspend;
    public bool IsPrivileged => inner.IsPrivileged;
    public string? Source => inner.Source ?? source;
    public bool PortsAreResolvedElsewhere => inner.PortsAreResolvedElsewhere;
    public string? RunsWorkflowFrom => inner.RunsWorkflowFrom;

    public IWorkflowBlockPlugin Create() => inner.Create();
}

internal sealed class PluginScopedWorkflowBlockRegistration(
    IWorkflowBlockRegistration inner,
    string ownerPluginTypeId,
    PluginManifestPermissions requestedFallback,
    string source) : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        inner.GetWorkflowBlockFactories()
            .Select(f => (IWorkflowBlockFactory)new PluginScopedWorkflowBlockFactory(f, ownerPluginTypeId, requestedFallback, source))
            .ToArray();
}

internal static class PluginBlockSource
{
    public static string Of(string pluginTypeId, string? version) =>
        version is null ? pluginTypeId : $"{pluginTypeId}@{version}";
}

internal sealed class DenyAllBlockServiceProvider : IServiceProvider
{
    public static readonly DenyAllBlockServiceProvider Instance = new();
    private DenyAllBlockServiceProvider() { }
    public object? GetService(Type serviceType) => null;
}

internal sealed class PluginBlockSubCanvasRefusal : ISubCanvasExecutor
{
    public static readonly PluginBlockSubCanvasRefusal Instance = new();
    private PluginBlockSubCanvasRefusal() { }

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        string subCanvasName, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken)
        => Task.FromException<IReadOnlyDictionary<string, object?>>(Refused());

    public Task<SubCanvasResult> TryExecuteAsync(
        string subCanvasName, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken)
        => Task.FromException<SubCanvasResult>(Refused());

    private static InvalidOperationException Refused() =>
        new("A plugin block runs no sub-canvas: sub-canvases belong to the host's built-in control-flow blocks.");
}

internal sealed class PluginBlockExpressionRefusal : IWorkflowBlockExpressions
{
    public static readonly PluginBlockExpressionRefusal Instance = new();
    private PluginBlockExpressionRefusal() { }

    public object? Evaluate(string input, IReadOnlyDictionary<string, object?> variables) =>
        throw new InvalidOperationException(
            "A plugin block evaluates no engine expression: it receives its inputs as values.");
}
