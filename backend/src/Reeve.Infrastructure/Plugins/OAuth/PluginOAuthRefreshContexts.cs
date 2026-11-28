using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.OAuth;

internal static class PluginOAuthRefreshContexts
{
    internal static IDisposable EnterOwnerScope(Guid pluginInstanceId) =>
        OAuthRefreshContextRegistry.EnterOwnerScope(pluginInstanceId);

    internal static bool TryGet(Guid pluginInstanceId, out OAuthRefreshContext context) =>
        OAuthRefreshContextRegistry.TryGet(pluginInstanceId, out context);
}
