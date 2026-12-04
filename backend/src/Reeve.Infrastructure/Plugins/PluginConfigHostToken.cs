using System.Diagnostics.CodeAnalysis;
using System.Net;
using Microsoft.Extensions.Logging;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins;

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
    RegistrationFailed,
}

public sealed record PluginConfigHostFault(PluginConfigHostTokenFault Code, string Message)
{
    public static PluginConfigHostFault Of(string token, PluginConfigHostTokenFault code) =>
        new(code, PluginConfigHostToken.Describe(token, code));

    public static PluginConfigHostFault NoFactoryFor(string pluginTypeId) =>
        new(PluginConfigHostTokenFault.NoFactory, $"the artifact exports no factory for plugin type '{pluginTypeId}'.");

    public static PluginConfigHostFault RegistrationThrew(IReadOnlyList<string> failures) =>
        new(PluginConfigHostTokenFault.RegistrationFailed,
            $"the artifact's plugin registration failed, so its factories cannot be checked: {string.Join("; ", failures)}");

    public static PluginConfigHostFault UninspectableArtifact(Exception ex) =>
        new(PluginConfigHostTokenFault.Uninspectable,
            $"the artifact could not be inspected for the fields its host tokens name: {ex.Message}");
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

    public static IReadOnlyList<PluginConfigHostFault> FactoryFaults(IPluginFactory factory, IEnumerable<string>? manifestHosts) =>
        FieldFaults(Requested(factory.RequestedHosts, manifestHosts), factory.ConfigurationSchema);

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

public static class PluginConfigHostFields
{
    public const string WriteRefusedCode = "settings.config-host-field";

    public static IReadOnlySet<string> ReadBy(IEnumerable<string>? hosts) =>
        PluginConfigHostToken.ParseAll(hosts)
            .Select(token => token.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> Changed(
        IReadOnlySet<string> fields, IReadOnlyDictionary<string, string> stored, IReadOnlyDictionary<string, string> written) =>
        fields
            .Where(field =>
            {
                var current = ValuesOf(stored, field).FirstOrDefault(value => value.Length > 0) ?? string.Empty;
                var next = ValuesOf(written, field);
                return next.Count == 0 ? current.Length > 0 : next.Any(value => !string.Equals(value, current, StringComparison.Ordinal));
            })
            .ToList();

    public static IReadOnlyList<string> Unconfirmed(
        IReadOnlySet<string> fields,
        IReadOnlyDictionary<string, string> result,
        IReadOnlyDictionary<string, string>? stored,
        IEnumerable<IReadOnlyDictionary<string, object?>> ownerAnswers)
    {
        var answers = ownerAnswers.ToList();
        bool Confirmed(string field, string value) =>
            (stored is not null && ValuesOf(stored, field).Any(storedValue => SameEntry(storedValue, value)))
            || answers.Any(step => step
                .Where(pair => string.Equals(pair.Key, field, StringComparison.OrdinalIgnoreCase))
                .Any(pair => ConfigFlow.FlowAnswerValue.AsString(pair.Value) is { } entered && SameEntry(entered, value)));
        return fields
            .Where(field => ValuesOf(result, field).Any(value => value.Trim().Length > 0 && !Confirmed(field, value)))
            .ToList();
    }

    private static bool SameEntry(string entered, string value) =>
        string.Equals(entered.Trim(), value.Trim(), StringComparison.Ordinal);

    private static List<string> ValuesOf(IReadOnlyDictionary<string, string> config, string field) =>
        config
            .Where(pair => string.Equals(pair.Key, field, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value ?? string.Empty)
            .ToList();
}

internal static class PluginHostPatterns
{
    public static IReadOnlyList<SsrfHostPattern> Of(PluginHostScope scope, ILogger? logger) =>
        scope.AllowAnyHost
            ? Array.Empty<SsrfHostPattern>()
            : scope.Tokens
                .Where(token => !PluginConfigHostToken.IsConfigToken(token) && !token.TrimStart().StartsWith('['))
                .Select(token => SsrfHostPattern.TryParse(token, logger))
                .OfType<SsrfHostPattern>()
                .Select(Canonical)
                .ToList();

    public static bool NamesAnAddress(string token)
    {
        var raw = token.Trim();
        return HostPartNamesAnAddress(raw) || HostPartNamesAnAddress(EgressHostName.Normalize(raw));
    }

    private static bool HostPartNamesAnAddress(string host)
    {
        if (host.IndexOfAny(['[', ']']) >= 0 || host.Count(c => c == ':') > 1) return true;
        var colon = host.IndexOf(':');
        if (colon >= 0) host = host[..colon];
        host = host.TrimEnd('.');
        var last = host[(host.LastIndexOf('.') + 1)..];
        return IPAddress.TryParse(host, out _) || (last.Length > 0 && last.All(char.IsAsciiDigit));
    }

    public static string AddressRefusal(string token) =>
        $"'{token}' names an IP address. A manifest names hosts by DNS name only; an address the owner chooses goes in a config field "
        + "read by a config:{key}:url or config:{key}:host token.";

    private static SsrfHostPattern Canonical(SsrfHostPattern pattern)
    {
        var labels = pattern.Labels.Length > 1 && pattern.Labels[^1].Length == 0 ? pattern.Labels[..^1] : pattern.Labels;
        return pattern with { Labels = labels.Select(label => label is "*" or "**" ? label : EgressHostName.Normalize(label)).ToArray() };
    }
}
