using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledBlockOwner(
    string PluginTypeId,
    string AssemblyPath,
    string? Version,
    PluginManifestPermissions RequestedFallback);
