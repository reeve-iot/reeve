using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Plugins.OAuth;

internal sealed class PluginOAuthGrain(IApplicationScopes scopes) : Grain, IPluginOAuthGrain
{
    public async Task<OAuthFreshness> EnsureFreshAsync(bool force = false)
    {
        await using var scope = scopes.Open();
        var stopping = scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        return await scope.ServiceProvider.GetRequiredService<PluginOAuthRefresh>()
            .EnsureFreshAsync(this.GetPrimaryKey(), force, stopping);
    }
}
