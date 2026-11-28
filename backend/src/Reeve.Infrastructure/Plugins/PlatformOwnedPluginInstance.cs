using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Plugins;

public static class PlatformOwnedPluginInstance
{
    public static bool IsPlatformOwned(string pluginTypeId) =>
        string.Equals(pluginTypeId, SeedIds.SystemPluginTypeId, StringComparison.Ordinal);

    public static bool IsPlatformOwned(PluginInstance instance) => IsPlatformOwned(instance.PluginTypeId);

    public static IQueryable<PluginInstance> OperatorVisible(this IQueryable<PluginInstance> instances) =>
        instances.Where(instance => instance.PluginTypeId != SeedIds.SystemPluginTypeId);
}
