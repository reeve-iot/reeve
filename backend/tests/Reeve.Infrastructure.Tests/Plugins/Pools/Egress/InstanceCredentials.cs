using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

internal static class InstanceCredentials
{
    public static PoolInstanceCredentials WithoutHosts(PoolEgressGrants grants) =>
        new(new EphemeralDataProtectionProvider(), static () => NoHosts.Instance, grants);

    private sealed class NoHosts : IPooledInstanceHosts
    {
        public static readonly NoHosts Instance = new();

        public ValueTask<PooledInstanceHost> GetAsync(Guid instanceId, string? askingPoolId, CancellationToken cancellationToken) =>
            ValueTask.FromException<PooledInstanceHost>(new PoolCallException(PluginCallCodes.InstanceUnknown, "No instance runs here."));
    }
}
