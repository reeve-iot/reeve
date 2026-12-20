using System.Collections.Concurrent;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.OAuth;

internal static class PluginOAuthRefreshContexts
{
    private static readonly Store Entries = new();

    internal static IDisposable EnterOwnerScope(Guid pluginInstanceId) =>
        OAuthRefreshContextRegistry.EnterOwnerScope(pluginInstanceId, Entries);

    internal static void Forget(Guid pluginInstanceId) => Entries.Remove(pluginInstanceId);

    internal static bool TryGet(Guid pluginInstanceId, out OAuthRefreshContext context) =>
        Entries.TryGetEntry(pluginInstanceId, out context);

    private sealed class Store : IOAuthRefreshContextSink
    {
        private readonly ConcurrentDictionary<Guid, OAuthRefreshContext> entries = new();

        public void Register(Guid pluginInstanceId, OAuthRefreshContext context) =>
            entries[pluginInstanceId] = context;

        public void Remove(Guid pluginInstanceId) =>
            entries.TryRemove(pluginInstanceId, out _);

        public bool TryGetEntry(Guid pluginInstanceId, out OAuthRefreshContext context) =>
            entries.TryGetValue(pluginInstanceId, out context!);
    }
}
