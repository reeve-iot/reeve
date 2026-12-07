using System.Diagnostics.CodeAnalysis;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginPackaging.Hosts;

public enum PluginConfigHostTokenFault
{
    None,
    Malformed,
    UnknownMode,
    UndeclaredField,
    AmbiguousField,
    UnsupportedFieldType,
    ConflictingModes,
    NoFactory,
    Uninspectable,
}

public sealed record PluginConfigHostFault(PluginConfigHostTokenFault Code, string Message)
{
    public static PluginConfigHostFault Of(string token, PluginConfigHostTokenFault code) =>
        new(code, PluginConfigHostToken.Describe(token, code));

    public static PluginConfigHostFault NoFactoryFor(string pluginTypeId) =>
        new(PluginConfigHostTokenFault.NoFactory, $"the artifact exports no factory for plugin type '{pluginTypeId}'.");
}

public sealed record PluginConfigHostToken(string Key, PluginConfigHostMode Mode)
{
    public const string Prefix = PluginHostTokens.ConfigPrefix;

    public static bool IsConfigToken(string? token) =>
        token is not null && token.TrimStart().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static bool TryParse(
        string? token,
        [NotNullWhen(true)] out PluginConfigHostToken? parsed,
        out PluginConfigHostTokenFault fault)
    {
        parsed = null;
        fault = PluginConfigHostTokenFault.Malformed;
        if (token is null) return false;

        var trimmed = token.Trim();
        if (!trimmed.StartsWith(Prefix, StringComparison.Ordinal)) return false;

        var segments = trimmed[Prefix.Length..].Split(':');
        if (segments.Length != 2 || !PluginHostTokens.IsValidConfigKey(segments[0])) return false;

        if (!PluginHostTokens.TryParseMode(segments[1], out var mode))
        {
            fault = PluginConfigHostTokenFault.UnknownMode;
            return false;
        }

        parsed = new PluginConfigHostToken(segments[0], mode);
        fault = PluginConfigHostTokenFault.None;
        return true;
    }

    public static PluginConfigHostTokenFault CheckField(PluginConfigHostToken token, IEnumerable<PluginConfigField> schema)
    {
        var matches = schema.Where(f => string.Equals(f.Name, token.Key, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (matches.Count == 0) return PluginConfigHostTokenFault.UndeclaredField;
        if (matches.Count > 1) return PluginConfigHostTokenFault.AmbiguousField;
        return matches[0].Type is PluginConfigFieldType.Text or PluginConfigFieldType.Password
            ? PluginConfigHostTokenFault.None
            : PluginConfigHostTokenFault.UnsupportedFieldType;
    }

    public static bool AnyIn(IEnumerable<string>? hosts) => hosts?.Any(IsConfigToken) == true;

    public static IReadOnlyList<PluginConfigHostToken> ParseAll(IEnumerable<string>? hosts) =>
        (hosts ?? Array.Empty<string>())
            .Select(host => TryParse(host, out var token, out _) ? token : null)
            .OfType<PluginConfigHostToken>()
            .Distinct()
            .ToList();

    public static IReadOnlyList<PluginConfigHostFault> DeclaredFaults(
        PluginFactoryDescriptor? factory, string pluginTypeId, IEnumerable<string>? manifestHosts) =>
        factory is null
            ? [PluginConfigHostFault.NoFactoryFor(pluginTypeId)]
            : FieldFaults(Requested(factory.RequestedHosts, manifestHosts), factory.ConfigurationSchema);

    private static IEnumerable<string> Requested(IEnumerable<string>? factoryHosts, IEnumerable<string>? manifestHosts) =>
        (factoryHosts ?? Array.Empty<string>())
            .Concat(manifestHosts ?? Array.Empty<string>())
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .Distinct(StringComparer.Ordinal);

    public static IReadOnlyList<PluginConfigHostFault> FieldFaults(IEnumerable<string> hosts, IReadOnlyCollection<PluginConfigField> schema)
    {
        var faults = new List<PluginConfigHostFault>();
        var modes = new Dictionary<string, PluginConfigHostMode>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts.Where(IsConfigToken))
        {
            var fault = TryParse(host, out var parsed, out var grammarFault) ? CheckField(parsed, schema) : grammarFault;
            if (fault == PluginConfigHostTokenFault.None && ConflictsWith(modes, parsed!))
                fault = PluginConfigHostTokenFault.ConflictingModes;
            if (fault != PluginConfigHostTokenFault.None)
                faults.Add(PluginConfigHostFault.Of(host.Trim(), fault));
        }
        return faults;
    }

    public static bool ConflictsWith(IDictionary<string, PluginConfigHostMode> modesByKey, PluginConfigHostToken token)
    {
        if (modesByKey.TryGetValue(token.Key, out var mode)) return mode != token.Mode;
        modesByKey[token.Key] = token.Mode;
        return false;
    }

    public static string Describe(string token, PluginConfigHostTokenFault fault) => fault switch
    {
        PluginConfigHostTokenFault.UnknownMode =>
            $"Host token '{token}' names an unknown mode; expected config:{{key}}:url or config:{{key}}:host.",
        PluginConfigHostTokenFault.UndeclaredField =>
            $"Host token '{token}' names a config field the plugin does not declare.",
        PluginConfigHostTokenFault.AmbiguousField =>
            $"Host token '{token}' names more than one declared config field (names differing only in case).",
        PluginConfigHostTokenFault.UnsupportedFieldType =>
            $"Host token '{token}' names a config field that is not of type Text or Password.",
        PluginConfigHostTokenFault.ConflictingModes =>
            $"Host token '{token}' reads a config field that another host token reads in the other mode; a field is read as a URL or as a host, not both.",
        _ =>
            $"Host token '{token}' is malformed; expected config:{{key}}:url or config:{{key}}:host.",
    };
}
