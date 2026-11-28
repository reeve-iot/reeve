using ReeveWorkflow.Abstractions;

namespace Reeve.PluginAbstractions;

/// <summary>Metadata a WASM module reports via describe(); security-relevant fields live in the SIGNED
/// manifest. A permission or device-type echo here MUST equal the manifest's, or the loader rejects it.</summary>
public sealed record WasmPluginDescriptor(
    string SchemaVersion,
    IReadOnlyList<WasmBlockDescriptor> WorkflowBlocks,
    WasmPluginKind Kind = WasmPluginKind.Block,
    string? DisplayName = null,
    string? Description = null,
    string? Category = null,
    IReadOnlyList<PluginConfigField>? ConfigSchema = null,
    IReadOnlyList<string>? RequestedPermissions = null,
    IReadOnlyList<string>? RequestedDeviceTypes = null,
    IReadOnlyList<string>? RequestedHosts = null,
    bool ExposesPeerCall = false);

/// <summary>Descriptor for one workflow block exported by a WASM plugin module.</summary>
public sealed record WasmBlockDescriptor(
    string BlockTypeId,
    string DisplayName,
    string? Description,
    string? Category,
    IReadOnlyList<BlockPortDefinition> Inputs,
    IReadOnlyList<BlockPortDefinition> Outputs,
    bool IsIdempotent);
