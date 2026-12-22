using Reeve.Infrastructure.Plugins.Builds;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledScopeRequest(
    string PluginTypeId, PluginBuildRef Build, Guid SubjectId, IPluginHostServices HostServices,
    PluginDeclaration Declared, string? Version)
{
    public PooledRunContext? Run { get; init; }

    public ScopeKind Kind { get; init; } = ScopeKind.Flow;
}
