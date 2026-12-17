using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledSpecs
{
    public static PoolEgressSettings? Bind(PoolEgressAccess egress, PooledBindings bindings, PooledBinding bound, string poolId, Action beforeBind)
    {
        var settings = egress.Open(bound, poolId);
        beforeBind();
        try
        {
            bindings.Bind(bound);
        }
        catch
        {
            try
            {
                egress.Close(bound);
            }
            finally
            {
                bindings.Unbind(bound);
            }

            throw;
        }

        return settings;
    }

    public static CreateInstanceRequest Request(
        Guid instanceId,
        PooledBinding bound,
        IReadOnlyDictionary<string, string> config,
        string pluginTypeId,
        PoolFileOffer offer,
        string assemblySha256,
        IPluginHostServices host,
        PoolEgressSettings? settings,
        int cacheMaxEntries) =>
        new(
            instanceId,
            bound.BindingId,
            config,
            ScopeGrants.From(pluginTypeId, offer.AssemblyPath, assemblySha256, host, PooledFacades.NamesHeldBy(host, PooledBindingKind.Instance), settings, cacheMaxEntries, offer.FilesDigest));
}
