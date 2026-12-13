using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed class PoolEgressAccess(
    PoolEgressGrants grants, PoolEgressProxy proxy, IOptions<SsrfGuardOptions> guardOptions, IPluginGrantStore grantStore,
    IServiceScopeFactory scopeFactory, PoolLaunches launches)
{
    public Task<bool> WouldRefuseStartAsync(IPluginFactory factory, string poolId, CancellationToken cancellationToken) =>
        WouldRefuseStartAsync(factory.PluginTypeId, PluginRequestedPermissionsResolver.FromFactory(factory), poolId, cancellationToken);

    public async Task<bool> WouldRefuseStartAsync(
        string pluginTypeId, PluginManifestPermissions builtInFallback, string poolId, CancellationToken cancellationToken)
    {
        if (!launches.Connects(poolId) || proxy.AdvertisedEndPoint is not null)
        {
            return false;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var (repositoryId, requested) = await PluginRequestedPermissionsResolver
            .ResolveAsync(db, pluginTypeId, builtInFallback, cancellationToken)
            .ConfigureAwait(false);
        var stored = await grantStore.LoadAsync(repositoryId, pluginTypeId, cancellationToken).ConfigureAwait(false);
        var effective = PluginEffectiveGrant.Resolve(repositoryId, requested, stored);
        return effective.Codes.Contains(PluginPermissions.HttpOutbound);
    }

    public PoolEgressSettings? Open(PooledBinding binding, string poolId)
    {
        var outside = launches.Connects(poolId);
        (string Host, int Port)? advertised = null;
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
            var (host, port) = advertised ?? LoopbackEndPoint();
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
