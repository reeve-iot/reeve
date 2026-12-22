using Reeve.Infrastructure.Plugins.Builds;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledPartsOwner(
    string PluginTypeId,
    PluginBuildRef Build,
    string? Version,
    PluginManifestPermissions RequestedFallback,
    PluginDeclaration Declared)
{
    internal PooledScopeRequest ScopeRequest(Guid subjectId, IPluginHostServices hostServices) =>
        new(PluginTypeId, Build, subjectId, hostServices, Declared, Version);
}
