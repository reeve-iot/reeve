using Orleans;

namespace Reeve.Infrastructure.Plugins.OAuth;

[Alias("reeve.oauth.IPluginOAuthGrain")]
public interface IPluginOAuthGrain : IGrainWithGuidKey
{
    [Alias("EnsureFresh"), ResponseTimeout("00:00:20")]
    Task<OAuthFreshness> EnsureFreshAsync(bool force = false);
}
