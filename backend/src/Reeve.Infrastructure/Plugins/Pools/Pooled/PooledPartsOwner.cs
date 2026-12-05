using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledPartsOwner(
    string PluginTypeId,
    string AssemblyPath,
    string? Version,
    PluginManifestPermissions RequestedFallback,
    PluginDeclaration Declared);
