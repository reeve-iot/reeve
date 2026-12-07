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

/// <summary>Receives the refresh context a plugin instance registers or removes while an owner scope is entered. The
/// host supplies the sink that stores them; a plugin's own test may supply one to capture them. It exposes no read.</summary>
public interface IOAuthRefreshContextSink
{
    /// <summary>Stores the refresh context the owning instance registered.</summary>
    void Register(Guid pluginInstanceId, OAuthRefreshContext context);

    /// <summary>Drops the refresh context the owning instance removed.</summary>
    void Remove(Guid pluginInstanceId);
}

/// <summary>Where an OAuth-client plugin instance registers the refresh context its tokens are refreshed with.
/// The host enters the owner scope around the instance's lifecycle calls, and <see cref="Register"/> and
/// <see cref="Remove"/> then act only on that instance's own entry. The SDK exposes no read of the entries.</summary>
public static class OAuthRefreshContextRegistry
{
    private static readonly AsyncLocal<Ambient?> ambient = new();

    /// <summary>Makes <paramref name="sink"/> receive the registrations made on this call context for the plugin
    /// instance until the returned scope is disposed. The host enters this scope around an instance's lifecycle calls;
    /// other code, such as a plugin's own test, enters it only to capture what that flow registers.</summary>
    public static IDisposable EnterOwnerScope(Guid pluginInstanceId, IOAuthRefreshContextSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var previous = ambient.Value;
        ambient.Value = new Ambient(pluginInstanceId, sink);
        return new OwnerScope(previous);
    }

    /// <summary>Registers the refresh context of the calling plugin instance.</summary>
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

        owner.Sink.Register(pluginInstanceId, context);
    }

    /// <summary>Removes the refresh context of the calling plugin instance; a call for another instance does nothing.</summary>
    public static void Remove(Guid pluginInstanceId)
    {
        var owner = ambient.Value;
        if (owner is null || owner.Owner != pluginInstanceId)
        {
            return;
        }

        try
        {
            owner.Sink.Remove(pluginInstanceId);
        }
        catch (Exception)
        {
        }
    }

    private sealed record Ambient(Guid Owner, IOAuthRefreshContextSink Sink);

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
