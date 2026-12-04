using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledPartsOwner(
    string PluginTypeId,
    string AssemblyPath,
    string? Version,
    PluginManifestPermissions RequestedFallback);
