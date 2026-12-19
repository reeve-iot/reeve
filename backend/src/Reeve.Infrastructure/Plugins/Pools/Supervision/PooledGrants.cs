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
        Lookup(generation, factory, pluginTypeId)?.Grant;

    internal static PluginDeviceTypeScope? DeviceReadScopeOf(IGeneration? generation, IPluginFactory? factory, string pluginTypeId)
    {
        if (Lookup(generation, factory, pluginTypeId) is not { } found || !found.Grant.Codes.Contains(PluginPermissions.DevicesRead))
        {
            return null;
        }

        return found.Grant.DeviceTypes.IsAllTypes && found.StoredDeviceTypes.Count > 0 ? PluginDeviceTypeScope.NoTypes : found.Grant.DeviceTypes;
    }

    private sealed record Found(PluginEffectiveGrant Grant, IReadOnlyCollection<string> StoredDeviceTypes);

    private static Found? Lookup(IGeneration? generation, IPluginFactory? factory, string pluginTypeId)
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
        return new Found(PluginEffectiveGrant.Resolve(repositoryId, PluginRequestedPermissionsResolver.FromFactory(factory), stored), stored?.DeviceTypes ?? []);
    }
}
