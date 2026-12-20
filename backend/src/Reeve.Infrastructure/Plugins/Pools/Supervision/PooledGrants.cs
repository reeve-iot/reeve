using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal static class PooledGrants
{
    public static bool Allows(IGeneration? generation, IPluginFactory? factory, string pluginTypeId, string code) =>
        EffectiveOf(generation, factory, pluginTypeId)?.Codes.Contains(code) ?? false;

    internal static PluginEffectiveGrant? EffectiveOf(IGeneration? generation, IPluginFactory? factory, string pluginTypeId) =>
        Lookup(generation, factory, pluginTypeId);

    internal static PluginDeviceTypeScope? DeviceReadScopeOf(IGeneration? generation, IPluginFactory? factory, string pluginTypeId)
    {
        return Lookup(generation, factory, pluginTypeId) is { } grant && grant.Codes.Contains(PluginPermissions.DevicesRead) ? grant.DeviceTypes : null;
    }

    private static PluginEffectiveGrant? Lookup(IGeneration? generation, IPluginFactory? factory, string pluginTypeId)
    {
        if (generation is null || factory is null)
        {
            return null;
        }

        var entry = generation.Get<PluginTypeState>(PluginTypeCatchUp.AggregateType).Types.GetValueOrDefault(PluginTypeState.Fold(pluginTypeId));
        if (PluginTypeState.Uninstalled(entry))
        {
            return null;
        }

        var repositoryId = entry?.RepositoryId ?? PluginGrant.BundledRepositoryId;
        var stored = generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).Lookup(repositoryId, pluginTypeId);
        return PluginEffectiveGrant.Resolve(repositoryId, PluginRequestedPermissionsResolver.FromFactory(factory), stored);
    }
}
