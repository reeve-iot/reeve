using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Applications;

public static partial class MediaPlaneParameterRules
{
    public static string? Refusal(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var (name, value) in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            var reason = name switch
            {
                "lanHost" or "publicHost" => BareHost(value),
                "stunUrls" => StunUrls(value),
                MediaPlaneApplication.ReadTimeoutParameter => Seconds(value, 10, 16,
                    "The backend waits two seconds longer than the plane for a viewer, and the browser gives the whole negotiation twenty."),
                "trackGatherTimeout" => Seconds(value, 10, null,
                    "A camera that must start its encoder before it sends anything does not meet a shorter one, and its session is closed."),
                "stunGatherTimeout" => Seconds(value, 1, 6,
                    "A viewer's retry has eight seconds for the gather, the answer and ICE together."),
                _ => null,
            };
            if (reason is not null)
            {
                return $"The media plane's '{name}' {reason}";
            }
        }

        return null;
    }

    private static string? BareHost(string value)
    {
        if (IPAddress.TryParse(value, out var address)
            && string.Equals(address.ToString(), value, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return value.Length <= 253 && HostName().IsMatch(value)
            ? null
            : $"is '{value}', which is not a bare host. Give a name or an address alone, with no scheme, port or path, such as cameras.example.org or 192.0.2.10.";
    }

    private static string? StunUrls(string value)
    {
        foreach (var entry in value.Split(','))
        {
            if (!ViewerStunUrl.IsValid(entry))
            {
                return $"holds '{entry}', which is not written stun:<host or IP>[:<port>]. Separate the servers with commas and no spaces, such as stun:192.0.2.1:3478,stun:[2001:db8::1].";
            }
        }

        return null;
    }

    private static string? Seconds(string value, int minimum, int? maximum, string why)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || !string.Equals(seconds.ToString(CultureInfo.InvariantCulture), value, StringComparison.Ordinal))
        {
            return $"is '{value}', which is not a whole number of seconds.";
        }

        if (seconds < minimum || seconds > maximum)
        {
            var range = maximum is { } top ? $"from {minimum} to {top} seconds" : $"at least {minimum} seconds";
            return $"is {seconds} seconds; it must be {range}. {why}";
        }

        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();
}
