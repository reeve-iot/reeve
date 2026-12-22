using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal static class PooledGrants
{
    public static bool Allows(PluginConfig? config, IPluginFactory? factory, string pluginTypeId, string code) =>
        EffectiveOf(config, factory, pluginTypeId)?.Codes.Contains(code) ?? false;

    internal static PluginEffectiveGrant? EffectiveOf(PluginConfig? config, IPluginFactory? factory, string pluginTypeId) =>
        Lookup(config, factory, pluginTypeId);

    internal static PluginDeviceTypeScope? DeviceReadScopeOf(PluginConfig? config, IPluginFactory? factory, string pluginTypeId)
    {
        return Lookup(config, factory, pluginTypeId) is { } grant && grant.Codes.Contains(PluginPermissions.DevicesRead) ? grant.DeviceTypes : null;
    }

    private static PluginEffectiveGrant? Lookup(PluginConfig? config, IPluginFactory? factory, string pluginTypeId)
    {
        if (config is null || factory is null)
        {
            return null;
        }

        var entry = config.Types.Types.GetValueOrDefault(PluginTypeState.Fold(pluginTypeId));
        if (PluginTypeState.Uninstalled(entry))
        {
            return null;
        }

        var repositoryId = entry?.RepositoryId ?? PluginGrant.BundledRepositoryId;
        var stored = config.Grants.Lookup(repositoryId, pluginTypeId);
        return PluginEffectiveGrant.Resolve(repositoryId, PluginRequestedPermissionsResolver.FromFactory(factory), stored);
    }
}
