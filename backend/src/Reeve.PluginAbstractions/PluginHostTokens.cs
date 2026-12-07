namespace Reeve.PluginAbstractions;

/// <summary>How the host reads the value the owner typed into the config field a <c>config:</c> host token names.</summary>
public enum PluginConfigHostMode
{
    /// <summary>An absolute URL such as <c>http://192.168.1.20:8899/onvif</c>: its host is allowed on the URL's port,
    /// or on the scheme's default port when the URL names none.</summary>
    Url,

    /// <summary>A host name or IP address, optionally <c>host:port</c>: that host is allowed on the given port, or on
    /// any port when none is given.</summary>
    Host,
}

/// <summary>Builds host tokens for <see cref="IPluginFactory.RequestedHosts"/> and the manifest's <c>hosts</c> list.</summary>
public static class PluginHostTokens
{
    /// <summary>The prefix every config host token starts with.</summary>
    public const string ConfigPrefix = "config:";

    /// <summary>The token <c>config:{key}:{mode}</c>: "the host the owner typed into config field
    /// <paramref name="key"/>". The host resolves it per instance: each plugin instance may reach only
    /// the host its own config names, and an empty field adds no host. The field must be a <see cref="PluginConfigFieldType.Text"/> or
    /// <see cref="PluginConfigFieldType.Password"/> field of <see cref="IPluginFactory.ConfigurationSchema"/>, or the
    /// install is refused.</summary>
    /// <param name="key">The <see cref="PluginConfigField.Name"/> of the field: ASCII letters, digits, <c>_</c>,
    /// <c>-</c> or <c>.</c>. Pass a constant shared with the schema, or <c>nameof</c> of a settings property.</param>
    /// <param name="mode">How the host reads the field's value.</param>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or holds another character.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined mode.</exception>
    public static string FromConfig(string key, PluginConfigHostMode mode)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!IsValidConfigKey(key))
            throw new ArgumentException(
                $"Config field name '{key}' cannot appear in a host token; use ASCII letters, digits, '_', '-' or '.'.", nameof(key));
        return ConfigPrefix + key + ":" + ModeName(mode);
    }

    /// <summary>Whether <paramref name="key"/> may name a config field in a host token.</summary>
    public static bool IsValidConfigKey(string key) =>
        key.Length > 0 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal static string ModeName(PluginConfigHostMode mode) => mode switch
    {
        PluginConfigHostMode.Url => "url",
        PluginConfigHostMode.Host => "host",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown config host mode."),
    };

    /// <summary>Reads the mode segment of a config host token.</summary>
    public static bool TryParseMode(string text, out PluginConfigHostMode mode)
    {
        foreach (var candidate in Enum.GetValues<PluginConfigHostMode>())
        {
            if (string.Equals(ModeName(candidate), text, StringComparison.Ordinal))
            {
                mode = candidate;
                return true;
            }
        }
        mode = default;
        return false;
    }
}
