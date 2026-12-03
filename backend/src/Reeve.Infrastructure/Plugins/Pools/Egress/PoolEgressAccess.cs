using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed class PoolEgressAccess(PoolEgressGrants grants, PoolEgressProxy proxy, IOptions<SsrfGuardOptions> guardOptions)
{
    public PoolEgressSettings? Open(PooledBinding binding)
    {
        var credentials = grants.Open(binding);
        if (credentials is null)
        {
            return null;
        }

        try
        {
            var gate = binding.HostServices.TryGet<PluginEgressGate>()
                ?? throw new InvalidOperationException("The instance's host services lost their egress gate.");
            var endPoint = proxy.EndPoint;
            return new PoolEgressSettings(
                endPoint.Address.ToString(),
                endPoint.Port,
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

    private static int ConnectTimeoutMs(TimeSpan timeout) =>
        (int)Math.Max(1, Math.Min(timeout.TotalMilliseconds, int.MaxValue));
}
