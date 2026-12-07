using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginPackaging;

public sealed record PluginManifestDocument(
    string PluginTypeId,
    string Version,
    string DisplayName,
    string? DllAssetName,
    string Sha256,
    IReadOnlyList<string> Capabilities,
    string? MinBackendVersion,
    string? Signature,
    string? SignedBy,
    PluginManifestPermissions Permissions,
    PluginLoaderKind Loader,
    string? ModuleAssetName,
    string? AbiVersion,
    JsonElement? Deployment,
    bool PluginTypeIdWasPadded,
    IReadOnlyList<PluginBuildDeclaration>? Builds,
    PluginDeclaration? Declared,
    string? DeclaredProblem);
