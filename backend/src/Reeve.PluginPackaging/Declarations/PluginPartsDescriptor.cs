using System.Text.Json.Serialization;
using Reeve.PluginAbstractions;

namespace Reeve.PluginPackaging.Declarations;

public sealed record PluginPartsDescriptor(
    IReadOnlyList<BlockTypeDescriptor> Blocks,
    IReadOnlyList<TriggerTypeDescriptor> Triggers,
    IReadOnlyList<AlertSubscriberDescriptor> AlertSubscribers);

public sealed record TriggerTypeDescriptor(
    string TriggerTypeId,
    string DisplayName,
    string Description,
    IReadOnlyList<PluginConfigField> ConfigurationSchema,
    IReadOnlyList<TriggerPayloadFieldDescriptor> FirePayloadSchema);

public sealed record TriggerPayloadFieldDescriptor(string Name, string Type, string Description);

public sealed record AlertSubscriberDescriptor(string TypeName);

public sealed record BlockTypeDescriptor(
    string BlockTypeId,
    string DisplayName,
    string Description,
    string Category,
    IReadOnlyList<BlockPortDescriptor> Inputs,
    IReadOnlyList<BlockPortDescriptor> Outputs,
    IReadOnlyList<BlockConfigFieldDescriptor> ConfigurationSchema,
    bool IsIdempotent,
    bool IsPrivileged,
    string? Source,
    bool HasDynamicPorts,
    bool SupportsDeclaredOutputs,
    bool DeclaredOutputsCollect,
    IReadOnlyList<BlockTypeParameterDescriptor> TypeParameters,
    IReadOnlyList<BlockSubCanvasDescriptor> SubCanvases,
    bool OnlyDrivesItsSubCanvases,
    bool CanSuspend,
    bool PortsAreResolvedElsewhere,
    string? RunsWorkflowFrom);

public sealed record BlockSubCanvasDescriptor(
    string Name,
    IReadOnlyList<BlockPortDescriptor> Inputs,
    IReadOnlyList<BlockPortDescriptor> Outputs);

public sealed record BlockPortDescriptor(
    string Name,
    string DisplayName,
    string Type,
    bool IsRequired,
    IReadOnlyList<string>? AllowedValues,
    IReadOnlyList<BlockScopeVariableDescriptor> ScopeVariables,
    bool Sensitive);

public sealed record BlockScopeVariableDescriptor(string Name, string Type);

public sealed record BlockConfigFieldDescriptor(
    string Name,
    string Label,
    BlockConfigFieldType Type,
    bool Required,
    string? DefaultValue,
    string? Description,
    IReadOnlyList<string>? AllowedValues);

[JsonConverter(typeof(StrictStringEnumConverter<BlockConfigFieldType>))]
public enum BlockConfigFieldType
{
    String,
    Number,
    Boolean,
    Int,
    Code,
    Enum,
}

public sealed record BlockTypeParameterDescriptor(string Name, IReadOnlyList<string> Constraints);
