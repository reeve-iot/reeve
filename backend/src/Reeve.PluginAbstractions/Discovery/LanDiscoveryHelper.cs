using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Reeve.PluginAbstractions.Discovery;

/// <summary>One device discovered by an SSDP (UPnP) <c>M-SEARCH</c> — what a UPnP-family driver (DLNA renderers,
/// Sonos) needs to then fetch the device-description document at <see cref="Location"/>.</summary>
public sealed record SsdpDevice(
    string? Location,
    string? SearchTarget,
    string? UniqueServiceName,
    string? Server,
    string Address,
    IReadOnlyDictionary<string, string> Headers);

/// <summary>Shared LAN-discovery helper for native plugins: dependency-free SSDP (UPnP <c>M-SEARCH</c>) discovery for
/// the DLNA/Sonos family. mDNS/Zeroconf (Hue, Cast, Shelly) is deliberately NOT bundled — this SDK is dependency-light, so mDNS-based plugins should reference a Zeroconf library directly (as the shipped ESPHome plugin does).</summary>
public static class LanDiscoveryHelper
{
    private static readonly IPEndPoint SsdpMulticast = new(IPAddress.Parse("239.255.255.250"), 1900);

    /// <summary>Sends an SSDP <c>M-SEARCH</c> for <paramref name="searchTarget"/> and collects responding devices until
    /// <paramref name="timeout"/> elapses, de-duplicated by USN. Best-effort: network errors yield the devices found so far rather than throwing.</summary>
    public static async Task<IReadOnlyList<SsdpDevice>> SearchSsdpAsync(
        string searchTarget, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(searchTarget);

        var mx = Math.Clamp((int)timeout.TotalSeconds, 1, 5);
        var request =
            "M-SEARCH * HTTP/1.1\r\n" +
            "HOST: 239.255.255.250:1900\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            $"MX: {mx}\r\n" +
            $"ST: {searchTarget}\r\n\r\n";
        var payload = Encoding.ASCII.GetBytes(request);

        var found = new Dictionary<string, SsdpDevice>(StringComparer.Ordinal);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            await udp.SendAsync(payload, payload.Length, SsdpMulticast).ConfigureAwait(false);
            while (!cts.IsCancellationRequested)
            {
                var result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                var parsed = ParseSsdpResponse(
                    Encoding.ASCII.GetString(result.Buffer), result.RemoteEndPoint.Address.ToString());
                if (parsed is not null)
                {
                    var key = parsed.UniqueServiceName ?? $"{parsed.Address}|{parsed.Location}";
                    found[key] = parsed;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }

        return found.Values.ToList();
    }

    /// <summary>Parses one SSDP response datagram received from <paramref name="address"/>: the status line is skipped and
    /// the headers are read case-insensitively. Returns <see langword="null"/> when the datagram carries no headers.</summary>
    public static SsdpDevice? ParseSsdpResponse(string response, string address)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(address);
        if (string.IsNullOrWhiteSpace(response))
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = response.Split('\n');
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Length > 0)
            {
                headers[name] = value;
            }
        }

        if (headers.Count == 0)
        {
            return null;
        }

        string? Get(string key) => headers.TryGetValue(key, out var v) && v.Length > 0 ? v : null;

        return new SsdpDevice(
            Location: Get("LOCATION"),
            SearchTarget: Get("ST"),
            UniqueServiceName: Get("USN"),
            Server: Get("SERVER"),
            Address: address,
            Headers: headers);
    }
}
