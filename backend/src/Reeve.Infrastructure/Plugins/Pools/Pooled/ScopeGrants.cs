using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class ScopeGrants
{
    public static ScopeGrant From(
        string pluginTypeId,
        string assemblyPath,
        string assemblySha256,
        IPluginHostServices host,
        IReadOnlyList<string> facades,
        PoolEgressSettings? egress,
        int cacheMaxEntries,
        string? filesDigest) =>
        new(
            pluginTypeId,
            assemblyPath,
            assemblySha256,
            host.ReplicaId,
            host.GrantedPermissions.ToList(),
            host.GrantedDeviceTypes.IsAllTypes,
            host.GrantedDeviceTypes.ToNames().ToList(),
            (int)LowestEnabledLevel(host.Logger),
            facades,
            egress,
            cacheMaxEntries,
            filesDigest);

    private static LogLevel LowestEnabledLevel(ILogger logger)
    {
        foreach (var level in Enum.GetValues<LogLevel>().Where(level => level != LogLevel.None).Order())
        {
            if (logger.IsEnabled(level))
            {
                return level;
            }
        }

        return LogLevel.None;
    }
}
