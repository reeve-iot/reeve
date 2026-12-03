using System.Collections.Concurrent;
using System.Text;

namespace Reeve.PluginAbstractions;

/// <summary>Per-plugin-instance OAuth refresh context. It lives in PluginAbstractions so OAuth-client plugins
/// can reference it without depending on Infrastructure. ClientSecret is server-only, never sent to a browser.</summary>
public sealed record OAuthRefreshContext(string TokenEndpoint, string ClientId, string ClientSecret)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("TokenEndpoint = ").Append(TokenEndpoint)
            .Append(", ClientId = ").Append(ClientId)
            .Append(", ClientSecret = ***");
        return true;
    }
}

/// <summary>Where an OAuth-client plugin instance registers the refresh context the host uses to refresh its tokens.
/// <see cref="Register"/> and <see cref="Remove"/> act only on the calling instance's own entry, and the SDK exposes no
/// read of the entries.</summary>
public static class OAuthRefreshContextRegistry
{
    private static readonly ConcurrentDictionary<Guid, OAuthRefreshContext> entries = new();

    private static readonly AsyncLocal<Ambient?> ambient = new();

    internal static IDisposable EnterOwnerScope(Guid pluginInstanceId) => Enter(new Ambient(pluginInstanceId, null));

    internal static IDisposable EnterOwnerScope(Guid pluginInstanceId, Action<OAuthRefreshContext?> forward)
    {
        ArgumentNullException.ThrowIfNull(forward);
        return Enter(new Ambient(pluginInstanceId, forward));
    }

    private static OwnerScope Enter(Ambient entered)
    {
        var previous = ambient.Value;
        ambient.Value = entered;
        return new OwnerScope(previous);
    }

    public static void Register(Guid pluginInstanceId, OAuthRefreshContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var owner = ambient.Value;
        if (owner is null || owner.Owner != pluginInstanceId)
        {
            throw new InvalidOperationException(
                "A plugin may only register the OAuth refresh context for its own instance " +
                "(call it from the plugin's StartAsync). Cross-instance registration is not permitted.");
        }

        if (owner.Forward is { } forward)
        {
            forward(context);
            return;
        }

        entries[pluginInstanceId] = context;
    }

    internal static bool TryGet(Guid pluginInstanceId, out OAuthRefreshContext context)
    {
        return entries.TryGetValue(pluginInstanceId, out context!);
    }

    public static void Remove(Guid pluginInstanceId)
    {
        var owner = ambient.Value;
        if (owner is null || owner.Owner != pluginInstanceId)
        {
            return;
        }

        if (owner.Forward is { } forward)
        {
            try
            {
                forward(null);
            }
            catch (Exception)
            {
            }

            return;
        }

        entries.TryRemove(pluginInstanceId, out _);
    }

    private sealed record Ambient(Guid Owner, Action<OAuthRefreshContext?>? Forward);

    private sealed class OwnerScope(Ambient? previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                ambient.Value = previous;
            }
        }
    }
}
