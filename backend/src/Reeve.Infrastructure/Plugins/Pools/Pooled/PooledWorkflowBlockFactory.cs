using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledWorkflowBlockFactory : IPluginScopedBlockFactory
{
    private readonly BlockTypeDescriptor descriptor;
    private readonly IReadOnlyCollection<BlockPortDefinition> inputs;
    private readonly IReadOnlyCollection<BlockPortDefinition> outputs;
    private readonly IReadOnlyCollection<BlockConfigFieldDefinition> configurationSchema;
    private readonly IReadOnlyList<WorkflowTypeParameter> typeParameters;
    private readonly IReadOnlyDictionary<string, SubCanvasPorts> subCanvases;
    private readonly IReadOnlySet<string> sensitiveInputs;

    public PooledWorkflowBlockFactory(PooledPartsOwner owner, BlockTypeDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(descriptor);
        Owner = owner;
        this.descriptor = descriptor;
        inputs = descriptor.Inputs.Select(Port).ToArray();
        sensitiveInputs = descriptor.Inputs.Where(port => port.Sensitive).Select(port => port.Name).ToHashSet(StringComparer.Ordinal);
        outputs = descriptor.Outputs.Select(Port).ToArray();
        configurationSchema = descriptor.ConfigurationSchema.Select(Field).ToArray();
        typeParameters = descriptor.TypeParameters.Select(parameter => new WorkflowTypeParameter(parameter.Name, parameter.Constraints)).ToArray();
        subCanvases = descriptor.SubCanvases.ToDictionary(
            canvas => canvas.Name,
            canvas => new SubCanvasPorts(canvas.Inputs.Select(Port).ToArray(), canvas.Outputs.Select(Port).ToArray()),
            StringComparer.Ordinal);
    }

    public PooledPartsOwner Owner { get; }

    public string OwnerPluginTypeId => Owner.PluginTypeId;

    public PluginManifestPermissions RequestedFallback => Owner.RequestedFallback;

    public string BlockTypeId => descriptor.BlockTypeId;

    public string DisplayName => descriptor.DisplayName;

    public string Description => descriptor.Description;

    public string Category => descriptor.Category;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => inputs;

    public IReadOnlyCollection<BlockPortDefinition> Outputs => outputs;

    public bool HasDynamicPorts => descriptor.HasDynamicPorts;

    public bool SupportsDeclaredOutputs => descriptor.SupportsDeclaredOutputs;

    public bool DeclaredOutputsCollect => descriptor.DeclaredOutputsCollect;

    public IReadOnlyList<WorkflowTypeParameter> TypeParameters => typeParameters;

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => configurationSchema;

    public IReadOnlyCollection<string> SubCanvasNames => subCanvases.Keys.ToArray();

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasInputs(string subCanvasName) => subCanvases[subCanvasName].Inputs;

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) => subCanvases[subCanvasName].Outputs;

    public bool IsIdempotent => descriptor.IsIdempotent;

    public bool OnlyDrivesItsSubCanvases => descriptor.OnlyDrivesItsSubCanvases;

    public bool CanSuspend => descriptor.CanSuspend;

    public bool IsPrivileged => descriptor.IsPrivileged;

    public string? Source => descriptor.Source ?? PluginBlockSource.Of(Owner.PluginTypeId, Owner.Version);

    public bool PortsAreResolvedElsewhere => descriptor.PortsAreResolvedElsewhere;

    public string? RunsWorkflowFrom => descriptor.RunsWorkflowFrom;

    public IWorkflowBlockPlugin Create() =>
        new PooledWorkflowBlockPlugin(Owner, descriptor.BlockTypeId, sensitiveInputs)
        {
            DynamicPortOutputs = descriptor.HasDynamicPorts ? descriptor.Outputs.Select(port => port.Name).ToHashSet(StringComparer.Ordinal) : null,
        };

    private static BlockPortDefinition Port(BlockPortDescriptor port)
    {
        if (!PortValueType.TryParseDeclaration(port.Type, out var type, out var error))
        {
            throw new InvalidOperationException(
                PoolCallLimits.CutMessage($"The port '{port.Name}' declares the type '{port.Type}', which does not read as a port type: {error}"));
        }

        return new BlockPortDefinition(port.Name, port.DisplayName, type, port.IsRequired, port.AllowedValues)
        {
            ScopeVariables = port.ScopeVariables.Select(variable => new ExpressionScopeVariable(variable.Name, variable.Type)).ToArray(),
            SecretValues = port.Sensitive,
        };
    }

    private static BlockConfigFieldDefinition Field(BlockConfigFieldDescriptor field) =>
        new(field.Name, field.Label, Enum.Parse<ConfigFieldType>(field.Type.ToString()), field.Required, field.DefaultValue, field.Description)
        {
            AllowedValues = field.AllowedValues,
        };

    private sealed record SubCanvasPorts(IReadOnlyCollection<BlockPortDefinition> Inputs, IReadOnlyCollection<BlockPortDefinition> Outputs);
}
