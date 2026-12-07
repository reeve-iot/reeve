namespace Reeve.PluginPackaging.Hosts;

internal static class PluginHostTokenRules
{
    public static string? Refuse(
        string token, IReadOnlyList<string> accepted, IDictionary<string, PluginAbstractions.PluginConfigHostMode> configModes)
    {
        if (PluginConfigHostToken.IsConfigToken(token))
        {
            if (!PluginConfigHostToken.TryParse(token, out var configToken, out var fault))
                return $"Manifest 'hosts': {PluginConfigHostToken.Describe(token, fault)}";
            if (PluginConfigHostToken.ConflictsWith(configModes, configToken))
                return $"Manifest 'hosts': {PluginConfigHostToken.Describe(token, PluginConfigHostTokenFault.ConflictingModes)}";
            if (accepted.Contains(token, StringComparer.Ordinal)) return null;
            return accepted.Any(t => string.Equals(t, token, StringComparison.OrdinalIgnoreCase))
                ? $"Manifest 'hosts' names config field token '{token}' twice in different case."
                : null;
        }
        if (NamesAnAddress(token))
            return $"Manifest 'hosts' entry {AddressRefusal(token)}";
        if (SsrfHostPattern.TryParse(token) is null)
            return $"Manifest 'hosts' entry '{token}' is not a valid host pattern (expected an exact host, *.example.com, **.example.com, or host:port).";
        return null;
    }

    private static bool NamesAnAddress(string token)
    {
        var raw = token.Trim();
        return HostPartNamesAnAddress(raw) || HostPartNamesAnAddress(DnsHostName.Normalize(raw));
    }

    private static string AddressRefusal(string token) =>
        $"'{token}' names an IP address. A manifest names hosts by DNS name only; an address the owner chooses goes in a config field "
        + "read by a config:{key}:url or config:{key}:host token.";

    private static bool HostPartNamesAnAddress(string host)
    {
        if (host.IndexOfAny(['[', ']']) >= 0 || host.Count(c => c == ':') > 1) return true;
        var colon = host.IndexOf(':');
        if (colon >= 0) host = host[..colon];
        host = host.TrimEnd('.');
        var last = host[(host.LastIndexOf('.') + 1)..];
        return System.Net.IPAddress.TryParse(host, out _) || (last.Length > 0 && last.All(char.IsAsciiDigit));
    }
}
