using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;

internal static class PooledCameraReads
{
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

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
