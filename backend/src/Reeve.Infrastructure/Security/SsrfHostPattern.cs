using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Security;

public sealed record SsrfHostPattern(string[] Labels, int? Port)
{
    public const string Rule =
        "a host name of letters, digits, '-' and '_' labels, optionally starting with a '*.' or '**.' wildcard label, or a bracketed IPv6 address, ending with an optional ':port' or ':*'; no scheme, path or spaces";

    private const int MaxLabelLength = 63;

    private static readonly IdnMapping Idn = new();

    public static SsrfHostPattern? TryParse(string entry, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(entry))
            return null;

        var hostPart = entry.Trim();
        string? portPart = null;
        if (hostPart.StartsWith('['))
        {
            var close = hostPart.IndexOf(']');
            var rest = close < 0 ? string.Empty : hostPart[(close + 1)..];
            if (close < 0 || (rest.Length > 0 && rest[0] != ':'))
                return Refuse(entry, $"expected {Rule}", logger);
            portPart = rest.Length > 0 ? rest[1..] : null;
            hostPart = hostPart[..(close + 1)];
        }
        else if (hostPart.LastIndexOf(':') is var lastColon and >= 0)
        {
            portPart = hostPart[(lastColon + 1)..];
            hostPart = hostPart[..lastColon];
        }

        int? port = null;
        if (portPart is not null and not "*")
        {
            if (portPart.Length is 0 or > 5 || !portPart.All(char.IsAsciiDigit) || int.Parse(portPart, CultureInfo.InvariantCulture) is < 1 or > 65535)
                return Refuse(entry, "the port must be a number from 1 to 65535 or '*'", logger);
            port = int.Parse(portPart, CultureInfo.InvariantCulture);
        }

        if (hostPart.StartsWith('['))
            return Ipv6Literal(hostPart[1..^1]) is { } address
                ? new SsrfHostPattern(address.Split('.'), port)
                : Refuse(entry, "a bracketed host must be an IPv6 address without a zone index", logger);

        if (hostPart.EndsWith('.'))
            hostPart = hostPart[..^1];

        var labels = hostPart.Split('.');
        if (labels[0] is "*" or "**" && labels.Length == 1)
            return Refuse(entry, "a wildcard must be followed by at least one domain label (e.g. *.example.com)", logger);

        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i] is "*" or "**")
            {
                if (i > 0)
                    return Refuse(entry, "a wildcard may only be the first label", logger);
                continue;
            }

            if (AsciiLabel(labels[i]) is not { } ascii)
                return Refuse(entry, $"expected {Rule}", logger);
            labels[i] = ascii;
        }

        return new SsrfHostPattern(labels, port);
    }

    private static string? Ipv6Literal(string text) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0
            ? address.ToString()
            : null;

    private static string? AsciiLabel(string label)
    {
        var ascii = label;
        if (!label.All(char.IsAscii))
        {
            try
            {
                ascii = Idn.GetAscii(label);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        return ascii.Length is > 0 and <= MaxLabelLength
            && ascii[0] != '-'
            && ascii[^1] != '-'
            && ascii.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                ? ascii.ToLowerInvariant()
                : null;
    }

    private static SsrfHostPattern? Refuse(string entry, string reason, ILogger? logger)
    {
        logger?.LogWarning("[SsrfGuard] Invalid host pattern '{Entry}': {Reason}; entry ignored.", entry, reason);
        return null;
    }

    public bool MatchesHost(string host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        var hostLabels = CanonicalHost(host).Split('.');
        return MatchLabels(Labels, 0, hostLabels, 0);
    }

    private static string CanonicalHost(string host)
    {
        var name = EgressHostName.Normalize(host);
        return name.Contains(':') && Ipv6Literal(name) is { } address ? address : name;
    }

    public bool Matches(string host, int port) =>
        MatchesHost(host) && (Port is null || Port == port);

    private static bool MatchLabels(string[] pattern, int pi, string[] host, int hi)
    {
        if (pi == pattern.Length && hi == host.Length) return true;
        if (pi == pattern.Length || hi == host.Length) return false;

        if (pattern[pi] == "**")
        {
            var remaining = pattern.Length - pi - 1;
            for (var consumed = 1; consumed <= host.Length - hi - remaining; consumed++)
            {
                if (MatchLabels(pattern, pi + 1, host, hi + consumed))
                    return true;
            }
            return false;
        }

        if (pattern[pi] == "*")
        {
            if (string.IsNullOrEmpty(host[hi])) return false;
            return MatchLabels(pattern, pi + 1, host, hi + 1);
        }

        if (!string.Equals(pattern[pi], host[hi], StringComparison.OrdinalIgnoreCase))
            return false;

        return MatchLabels(pattern, pi + 1, host, hi + 1);
    }
}
