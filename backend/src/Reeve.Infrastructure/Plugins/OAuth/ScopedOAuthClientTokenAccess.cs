using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.OAuth;

internal sealed class ScopedOAuthClientTokenAccess(IServiceScopeFactory scopeFactory, string ownerPluginTypeId) : IOAuthClientTokenAccess
{
    public async Task<OAuthClientTokenSet?> GetAsync(Guid pluginInstanceId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var ownsInstance = await services.GetRequiredService<ReeveDbContext>().PluginInstances.AsNoTracking()
            .AnyAsync(i => i.Id == pluginInstanceId && i.PluginTypeId == ownerPluginTypeId, ct);
        if (!ownsInstance) return null;

        var store = services.GetRequiredService<IPluginOAuthClientTokenStore>();
        var time = services.GetRequiredService<TimeProvider>();
        var options = services.GetRequiredService<IOptions<PluginOAuthOptions>>().Value;
        var (readable, stored) = await TryReadAsync(store, pluginInstanceId, ct);
        if (readable && (stored is null || options.IsFresh(stored.ExpiresAt, time)))
        {
            return stored;
        }

        var freshness = await EnsureFreshAsync(services.GetRequiredService<IBackendCluster>(), pluginInstanceId, ct);
        if (freshness is OAuthFreshness.SignInRequired)
        {
            throw Unavailable(freshness);
        }

        var current = await store.GetAsync(pluginInstanceId, ct);
        return current is null || freshness is OAuthFreshness.Fresh || current.ExpiresAt > time.GetUtcNow()
            ? current
            : throw Unavailable(freshness);
    }

    private static async Task<(bool Readable, OAuthClientTokenSet? Tokens)> TryReadAsync(
        IPluginOAuthClientTokenStore store, Guid pluginInstanceId, CancellationToken ct)
    {
        try
        {
            return (true, await store.GetAsync(pluginInstanceId, ct));
        }
        catch (CryptographicException)
        {
            return (false, null);
        }
    }

    private static async Task<OAuthFreshness> EnsureFreshAsync(IBackendCluster cluster, Guid pluginInstanceId, CancellationToken ct)
    {
        try
        {
            return await cluster.Grains.GetGrain<IPluginOAuthGrain>(pluginInstanceId).EnsureFreshAsync().WaitAsync(ct);
        }
        catch (TimeoutException)
        {
            return new OAuthFreshness.ProviderUnreachable();
        }
    }

    private static InvalidOperationException Unavailable(OAuthFreshness freshness) =>
        new(freshness switch
        {
            OAuthFreshness.ProviderUnreachable =>
                "The provider cannot be reached, so the expired sign-in was not renewed. It is tried again at the next use.",
            OAuthFreshness.Refused refused =>
                $"The provider refused to renew the expired sign-in: {refused.Reason}",
            OAuthFreshness.InstanceNotRunning =>
                "The expired sign-in was not renewed, because the plugin instance is not running or has not set its OAuth refresh context.",
            _ => "Sign in again in the plugin's settings. The stored sign-in can no longer be used.",
        });
}
