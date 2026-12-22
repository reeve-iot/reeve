using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledPartsOwner(
    string PluginTypeId,
    string AssemblyPath,
    string? Version,
    PluginManifestPermissions RequestedFallback,
    PluginDeclaration Declared)
{
    internal PooledScopeRequest ScopeRequest(Guid subjectId, IPluginHostServices hostServices) =>
        new(PluginTypeId, new Builds.PluginBuildRef.InDirectory(AssemblyPath), subjectId, hostServices, Declared, Version);
}
