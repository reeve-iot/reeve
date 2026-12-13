using System.Net;
using System.Net.Sockets;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;

internal static class PooledCameraReads
{
    public const string OriginLocalCode = "camera_origin_local";

    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    public static bool OnlyTheHostReaches(Uri baseUri)
    {
        var host = baseUri.DnsSafeHost.TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(baseUri.DnsSafeHost, out var parsed) && OnlyTheHostReaches(parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed);
    }

    private static bool OnlyTheHostReaches(IPAddress address) =>
        IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || IsIPv4LinkLocal(address);

    public static PooledPluginCallException OriginLocal() =>
        new(OriginLocalCode, "The plugin returned a media address that only the replica that hosts its pool can reach (a loopback or link-local address). A camera plugin has to return the camera's own address, one that every replica can reach.");

    private static bool IsIPv4LinkLocal(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes() is [169, 254, _, _];

    public static CameraMediaOrigin ToSdk(MediaOriginWire wire)
    {
        if (!Uri.TryCreate(wire.BaseUri, UriKind.Absolute, out var baseUri))
        {
            throw PooledCallFailures.Malformed("The media origin's BaseUri is not an absolute URI.");
        }

        return new CameraMediaOrigin(baseUri, wire.SnapshotPath, wire.MseStreamPath, wire.Headers)
        {
            EventSnapshotPathTemplate = wire.EventSnapshotPathTemplate,
            EventClipPathTemplate = wire.EventClipPathTemplate,
        };
    }

    public static CameraPlaneIngest ToSdk(PlaneIngestWire wire)
    {
        if (CameraWireMapping.ToSdk(wire.Kind) == CameraPlaneIngestKind.HostNegotiated)
        {
            return CameraPlaneIngest.HostNegotiated;
        }

        if (wire.Address is null || !Uri.TryCreate(wire.Address, UriKind.Absolute, out var address))
        {
            throw PooledCallFailures.Malformed("The pull plane ingest's Address is missing or not an absolute URI.");
        }

        return CameraPlaneIngest.Pull(address, wire.Username, wire.Password);
    }
}
