using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed class PoolEgressAccess(
    PoolEgressGrants grants, PoolInstanceCredentials instances, PoolEgressProxy proxy, IOptions<SsrfGuardOptions> guardOptions, IPluginGrantStore grantStore,
    IServiceScopeFactory scopeFactory)
{
    public Task<bool> WouldRefuseStartAsync(IPluginFactory factory, string poolId, CancellationToken cancellationToken) =>
        WouldRefuseStartAsync(factory.PluginTypeId, PluginRequestedPermissionsResolver.WithoutInstallation(factory), poolId, cancellationToken);

    public async Task<bool> WouldRefuseStartAsync(
        string pluginTypeId, PluginManifestPermissions? loadedDeclaration, string poolId, CancellationToken cancellationToken)
    {
        if (proxy.AdvertisedEndPoint is not null)
        {
            return false;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var (repositoryId, requested) = await PluginRequestedPermissionsResolver
            .ResolveAsync(db, pluginTypeId, loadedDeclaration, cancellationToken)
            .ConfigureAwait(false);
        var stored = await grantStore.LoadAsync(repositoryId, pluginTypeId, cancellationToken).ConfigureAwait(false);
        var effective = PluginEffectiveGrant.Resolve(repositoryId, requested, stored);
        return effective.Codes.Contains(PluginPermissions.HttpOutbound);
    }

    public PoolEgressSettings? Open(PooledBinding binding, string poolId)
    {
        if (binding.HostServices.TryGet<PluginEgressGate>() is not { } gate)
        {
            return null;
        }

        var (host, port) = proxy.AdvertisedEndPoint
            ?? throw PooledCallFailures.ProxyAddressMissing(binding.PluginTypeId, poolId);
        var ofInstance = binding.Kind == PooledBindingKind.Instance;
        var credentials = ofInstance ? instances.Issue(binding.SubjectId, poolId) : grants.Open(binding);
        if (credentials is null)
        {
            return null;
        }

        return new PoolEgressSettings(
            ofInstance ? string.Empty : host,
            ofInstance ? 0 : port,
            credentials.Username,
            credentials.Password,
            ConnectTimeoutMs(guardOptions.Value.ConnectTimeout),
            gate.MaxResponseContentBufferBytes);
    }

    public void Close(PooledBinding binding) => grants.Close(binding);

    private static int ConnectTimeoutMs(TimeSpan timeout) =>
        (int)Math.Max(1, Math.Min(timeout.TotalMilliseconds, int.MaxValue));
}
