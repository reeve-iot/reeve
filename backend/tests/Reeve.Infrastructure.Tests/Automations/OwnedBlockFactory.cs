using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

internal sealed class OwnedBlockFactory(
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

internal sealed class OwnedBlockRegistration(
    IWorkflowBlockRegistration inner,
    string ownerPluginTypeId,
    PluginManifestPermissions requestedFallback,
    string source) : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        inner.GetWorkflowBlockFactories()
            .Select(factory => (IWorkflowBlockFactory)new OwnedBlockFactory(factory, ownerPluginTypeId, requestedFallback, source))
            .ToArray();
}
