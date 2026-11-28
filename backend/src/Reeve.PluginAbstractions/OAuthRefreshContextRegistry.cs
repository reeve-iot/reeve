using System.Collections.Concurrent;

namespace Reeve.PluginAbstractions;

/// <summary>Per-plugin-instance OAuth refresh context. It lives in PluginAbstractions so OAuth-client plugins
/// can reference it without depending on Infrastructure. ClientSecret is server-only, never sent to a browser.</summary>
public sealed record OAuthRefreshContext(string TokenEndpoint, string ClientId, string ClientSecret);

/// <summary>Where an OAuth-client plugin instance registers the refresh context the host uses to refresh its tokens.
/// <see cref="Register"/> and <see cref="Remove"/> act only on the calling instance's own entry, and the SDK exposes no
/// read of the entries.</summary>
public static class OAuthRefreshContextRegistry
{
    private static readonly ConcurrentDictionary<Guid, OAuthRefreshContext> entries = new();

    private static readonly AsyncLocal<Guid?> ambientOwner = new();

    internal static IDisposable EnterOwnerScope(Guid pluginInstanceId)
    {
        var previous = ambientOwner.Value;
        ambientOwner.Value = pluginInstanceId;
        return new OwnerScope(previous);
    }

    public static void Register(Guid pluginInstanceId, OAuthRefreshContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var owner = ambientOwner.Value;
        if (owner is null || owner.Value != pluginInstanceId)
        {
            throw new InvalidOperationException(
                "A plugin may only register the OAuth refresh context for its own instance " +
                "(call it from the plugin's StartAsync). Cross-instance registration is not permitted.");
        }
        entries[pluginInstanceId] = context;
    }

    internal static bool TryGet(Guid pluginInstanceId, out OAuthRefreshContext context)
    {
        return entries.TryGetValue(pluginInstanceId, out context!);
    }

    public static void Remove(Guid pluginInstanceId)
    {
        var owner = ambientOwner.Value;
        if (owner is null || owner.Value != pluginInstanceId)
        {
            return;
        }
        entries.TryRemove(pluginInstanceId, out _);
    }

    private sealed class OwnerScope(Guid? previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                ambientOwner.Value = previous;
            }
        }
    }
}
