using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.OAuth;

public interface IRemoteOAuthRefreshContexts
{
    bool RunsInPool(Guid pluginInstanceId);

    Task<OAuthRefreshContext?> ReadAsync(Guid pluginInstanceId, CancellationToken cancellationToken);
}
