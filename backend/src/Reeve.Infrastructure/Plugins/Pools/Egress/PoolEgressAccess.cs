using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed class PoolEgressAccess(PoolEgressGrants grants, PoolEgressProxy proxy, IOptions<SsrfGuardOptions> guardOptions)
{
    public PoolEgressSettings? Open(PooledBinding binding, string poolId)
    {
        var outside = PoolIds.ConnectsFromOutside(poolId);
        (string Host, int Port) advertised = default;
        if (outside)
        {
            if (binding.HostServices.TryGet<PluginEgressGate>() is null)
            {
                return null;
            }

            advertised = proxy.AdvertisedEndPoint
                ?? throw PooledCallFailures.ProxyAddressMissing(binding.PluginTypeId, poolId);
        }

        var credentials = grants.Open(binding, outside ? PoolEgressListener.Network : PoolEgressListener.Loopback);
        if (credentials is null)
        {
            return null;
        }

        try
        {
            var gate = binding.HostServices.TryGet<PluginEgressGate>()
                ?? throw new InvalidOperationException("The binding's host services lost their egress gate.");
            var (host, port) = outside ? advertised : LoopbackEndPoint();
            return new PoolEgressSettings(
                host,
                port,
                credentials.Username,
                credentials.Password,
                ConnectTimeoutMs(guardOptions.Value.ConnectTimeout),
                gate.MaxResponseContentBufferBytes);
        }
        catch
        {
            grants.Close(binding);
            throw;
        }
    }

    public void Close(PooledBinding binding) => grants.Close(binding);

    private (string Host, int Port) LoopbackEndPoint()
    {
        var endPoint = proxy.EndPoint;
        return (endPoint.Address.ToString(), endPoint.Port);
    }

    private static int ConnectTimeoutMs(TimeSpan timeout) =>
        (int)Math.Max(1, Math.Min(timeout.TotalMilliseconds, int.MaxValue));
}
