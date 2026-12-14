using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.OAuth;

public interface IRemoteOAuthRefreshContexts
{
    Task<OAuthRefreshContext?> ReadAsync(Guid pluginInstanceId, CancellationToken cancellationToken);
}
