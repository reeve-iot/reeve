using System.Buffers;
using System.Net;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal static class EgressReportText
{
    private static readonly SearchValues<char> HostNameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");

    public static bool IsHost(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > TlsReportLimits.HostLength)
        {
            return false;
        }

        if (!host.AsSpan().ContainsAnyExcept(HostNameChars))
        {
            return true;
        }

        var literal = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
        return !literal.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || character is '[' or ']')
            && IPAddress.TryParse(literal, out _);
    }

    public static bool HasControlCharacter(string? text) => text is not null && text.Any(char.IsControl);
}
