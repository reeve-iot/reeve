using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Reeve.Application.Plugins;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Plugins;

public sealed record PluginConfigHost(string Field, string Host, int? Port)
{
    public string Display => Port is { } port
        ? (Host.Contains(':') ? $"[{Host}]:{port}" : $"{Host}:{port}")
        : Host;

    public PluginEgressEntry ToEgressEntry() =>
        new(new SsrfHostPattern(Host.Contains(':') ? [Host] : Host.Split('.'), Port), PluginEgressEntryOrigin.OwnerTyped);
}

public sealed record PluginConfigHostResolution(IReadOnlyList<PluginConfigHost> Hosts, IReadOnlyList<string> InvalidFields)
{
    public static readonly PluginConfigHostResolution None = new([], []);
}

public static class PluginConfigHosts
{
    public const string InvalidIssueCode = "config_host_invalid";

    public const string KeptSecretValue = "***";

    private const int MaxHostLength = 253;

    private static readonly Dictionary<string, int> DefaultPorts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["http"] = 80,
        ["https"] = 443,
        ["mqtt"] = 1883,
        ["mqtts"] = 8883,
        ["ws"] = 80,
        ["wss"] = 443,
    };

    public static PluginConfigHostResolution Resolve(IEnumerable<string> hostTokens, IReadOnlyDictionary<string, string>? config)
    {
        ArgumentNullException.ThrowIfNull(hostTokens);
        if (config is null) return PluginConfigHostResolution.None;

        var hosts = new List<PluginConfigHost>();
        var invalid = new List<string>();
        foreach (var token in PluginConfigHostToken.ParseAll(hostTokens))
        {
            if (!TryLookup(config, token.Key, out var field, out var value) || string.IsNullOrWhiteSpace(value))
                continue;
            if (TryParse(token.Mode, value, out var host, out var port))
                hosts.Add(new PluginConfigHost(field, host, port));
            else if (!invalid.Contains(field, StringComparer.OrdinalIgnoreCase))
                invalid.Add(field);
        }

        return new PluginConfigHostResolution(
            hosts.DistinctBy(h => (h.Field.ToLowerInvariant(), h.Host, h.Port)).ToArray(),
            invalid);
    }

    public static void RefuseInvalidOwnerValues(IEnumerable<string> hostTokens, IReadOnlyDictionary<string, string>? config)
    {
        ArgumentNullException.ThrowIfNull(hostTokens);
        if (config is null || config.Count == 0) return;
        var tokens = hostTokens.ToArray();
        if (!PluginConfigHostToken.AnyIn(tokens)) return;

        var entered = config
            .Where(pair => !string.Equals(pair.Value, KeptSecretValue, StringComparison.Ordinal)
                && !SecretReferenceParser.IsReference(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var invalid = Resolve(tokens, entered).InvalidFields;
        if (invalid.Count > 0)
            throw new PluginConfigFieldInvalidException(invalid);
    }

    public static IReadOnlyList<string> LabelsOf(IEnumerable<string> fields, IReadOnlyCollection<PluginConfigField>? schema) =>
        fields
            .Select(name => schema?.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))?.Label is { Length: > 0 } label
                ? label
                : name)
            .ToList();

    public static bool TryParse(PluginConfigHostMode mode, string? value, out string host, out int? port)
    {
        host = string.Empty;
        port = null;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        return mode switch
        {
            PluginConfigHostMode.Url => TryParseUrl(trimmed, out host, out port),
            PluginConfigHostMode.Host => TryParseHost(trimmed, out host, out port),
            _ => false,
        };
    }

    public static string? CanonicalHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return host;
        var name = host.Trim();
        if (name.StartsWith('[') && name.EndsWith(']')) name = name[1..^1];
        if (name.Contains(':'))
            return IPAddress.TryParse(name, out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6
                ? Canonical(Strip(v6))
                : name;
        return DnsHostName.Normalize(name);
    }

    private static bool TryLookup(IReadOnlyDictionary<string, string> config, string key, out string field, out string? value)
    {
        field = key;
        value = null;
        var found = false;
        foreach (var pair in config)
        {
            if (!string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            if (found && !string.Equals(pair.Key, key, StringComparison.Ordinal)) continue;
            field = pair.Key;
            value = pair.Value;
            found = true;
        }

        return found;
    }

    private static bool TryParseUrl(string value, out string host, out int? port)
    {
        host = string.Empty;
        port = null;
        if (value.Any(char.IsWhiteSpace)) return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !value.Contains("://", StringComparison.Ordinal))
            return false;
        if (uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return false;

        if (!TryAuthority(value, out var name, out var explicitPort)) return false;
        if (explicitPort is { } typed)
            port = typed;
        else if (DefaultPorts.TryGetValue(uri.Scheme, out var defaultPort))
            port = defaultPort;
        else
            return false;

        var dialled = uri.HostNameType == UriHostNameType.IPv6 ? CanonicalHost(uri.DnsSafeHost) : DnsHostName.Normalize(uri.IdnHost);
        return TryHostName(name, out host) && string.Equals(host, dialled, StringComparison.Ordinal);
    }

    private static bool TryAuthority(string url, out string name, out int? port)
    {
        name = string.Empty;
        port = null;
        var start = url.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = url.IndexOfAny(['/', '?', '#', '\\'], start);
        var authority = end < 0 ? url[start..] : url[start..end];
        authority = authority[(authority.LastIndexOf('@') + 1)..];
        string portText;
        if (authority.StartsWith('['))
        {
            if (!TryBracketedAuthority(authority, out name, out portText)) return false;
        }
        else
        {
            var colon = authority.IndexOf(':');
            name = colon < 0 ? authority : authority[..colon];
            portText = colon < 0 ? string.Empty : authority[(colon + 1)..];
        }
        return portText.Length == 0 || TryPort(portText, out port);
    }

    private static bool TryBracketedAuthority(string authority, out string name, out string portText)
    {
        name = string.Empty;
        portText = string.Empty;
        var close = authority.IndexOf(']');
        if (close < 0) return false;
        name = authority[1..close];
        var rest = authority[(close + 1)..];
        if (rest.Length > 0 && !rest.StartsWith(':')) return false;
        portText = rest.Length > 0 ? rest[1..] : string.Empty;
        return name.Contains(':');
    }

    private static bool TryBracketedHost(string value, out string name, out string? portText)
    {
        name = string.Empty;
        portText = null;
        var close = value.IndexOf(']');
        if (close < 0) return false;
        name = value[1..close];
        var rest = value[(close + 1)..];
        if (rest.Length > 0)
        {
            if (!rest.StartsWith(':')) return false;
            portText = rest[1..];
        }
        return name.Contains(':');
    }

    private static void SplitPlainHost(string value, out string name, out string? portText)
    {
        portText = null;
        var colons = value.Count(c => c == ':');
        if (colons > 1)
        {
            name = value;
        }
        else if (colons == 1)
        {
            var split = value.IndexOf(':');
            name = value[..split];
            portText = value[(split + 1)..];
        }
        else
        {
            name = value;
        }
    }

    private static bool TryPort(string text, out int? port)
    {
        port = null;
        if (text.Length == 0 || !text.All(char.IsAsciiDigit)
            || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed is < 1 or > 65535)
            return false;
        port = parsed;
        return true;
    }

    private static bool TryParseHost(string value, out string host, out int? port)
    {
        host = string.Empty;
        port = null;
        if (value.Any(c => char.IsWhiteSpace(c) || c is '/' or '@' or '?' or '#' or '\\')) return false;

        string name;
        string? portText = null;
        if (value.StartsWith('['))
        {
            if (!TryBracketedHost(value, out name, out portText)) return false;
        }
        else
        {
            SplitPlainHost(value, out name, out portText);
        }

        if (portText is not null && !TryPort(portText, out port))
            return false;

        return TryHostName(name, out host);
    }

    private static bool TryHostName(string name, out string host)
    {
        host = string.Empty;
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.Contains(':')) return TryIPv6(name, out host);

        var normalized = DnsHostName.Normalize(name);
        if (normalized.Length == 0 || normalized.Length > MaxHostLength) return false;
        var labels = normalized.Split('.');
        if (NamesIPv4(labels))
        {
            var typed = name.Trim().TrimEnd('.');
            if (!IsDottedQuad(typed)) return false;
            host = typed;
            return true;
        }

        if (Uri.CheckHostName(normalized) != UriHostNameType.Dns) return false;
        if (labels.Any(label => label.Length is 0 or > 63
                || !label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                || label.StartsWith('-') || label.EndsWith('-')))
            return false;
        host = normalized;
        return true;
    }

    private static bool TryIPv6(string name, out string host)
    {
        host = string.Empty;
        if (!name.All(c => char.IsAsciiHexDigit(c) || c is ':' or '.')) return false;
        var tail = name[(name.LastIndexOf(':') + 1)..];
        if (tail.Contains('.') && !IsDottedQuad(tail)) return false;
        if (!IPAddress.TryParse(name, out var v6) || v6.AddressFamily != AddressFamily.InterNetworkV6) return false;
        host = Canonical(v6);
        return true;
    }

    private static bool NamesIPv4(string[] labels) =>
        labels.All(label => label.Length > 0 && label.All(char.IsAsciiDigit))
        || (labels.Length <= 4 && labels.All(LooksNumeric));

    private static bool LooksNumeric(string label) =>
        label.Length > 0
        && (label.All(char.IsAsciiDigit) || (label.StartsWith("0x", StringComparison.Ordinal) && label[2..].All(char.IsAsciiHexDigit)));

    private static bool IsDottedQuad(string text)
    {
        var parts = text.Split('.');
        return parts.Length == 4 && parts.All(part => part.Length is >= 1 and <= 3
            && part.All(char.IsAsciiDigit)
            && (part.Length == 1 || part[0] != '0')
            && int.Parse(part, CultureInfo.InvariantCulture) <= 255);
    }

    private static string Canonical(IPAddress v6) =>
        v6.IsIPv4MappedToIPv6 ? v6.MapToIPv4().ToString() : v6.ToString();

    private static IPAddress Strip(IPAddress address) =>
        address.ScopeId == 0 ? address : new IPAddress(address.GetAddressBytes());
}
