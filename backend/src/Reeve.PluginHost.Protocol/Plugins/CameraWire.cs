using System.Text;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class CameraTargets
{
    public const string MediaOrigin = "plugin.camera.media-origin";
    public const string PlaneIngest = "plugin.camera.plane-ingest";
}

[JsonConverter(typeof(StrictStringEnumConverter<PlaneIngestKindWire>))]
public enum PlaneIngestKindWire
{
    Pull,
    HostNegotiated,
}

public sealed record CameraSourceRequest(Guid InstanceId, string SourceId);

public sealed record MediaOriginWire(
    string BaseUri,
    string? SnapshotPath,
    string? MseStreamPath,
    IReadOnlyDictionary<string, string> Headers,
    string? EventSnapshotPathTemplate,
    string? EventClipPathTemplate)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("Headers = ").Append(FlowWirePrint.Names(Headers.Keys))
            .Append(", SnapshotPath = ").Append(Set(SnapshotPath))
            .Append(", MseStreamPath = ").Append(Set(MseStreamPath))
            .Append(", EventSnapshotPathTemplate = ").Append(Set(EventSnapshotPathTemplate))
            .Append(", EventClipPathTemplate = ").Append(Set(EventClipPathTemplate));
        return true;
    }

    private static string Set(string? path) => path is null ? "unset" : "set";
}

public sealed record MediaOriginAnswer(MediaOriginWire? Origin);

public sealed record PlaneIngestWire(PlaneIngestKindWire Kind, string? Address, string? Username, string? Password)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Kind = ").Append(Kind.ToString());
        return true;
    }
}

public sealed record PlaneIngestAnswer(PlaneIngestWire? Ingest);

public static class CameraWireMapping
{
    public static MediaOriginWire ToWire(CameraMediaOrigin origin) =>
        new(
            origin.BaseUri.OriginalString,
            origin.SnapshotPath,
            origin.MseStreamPath,
            origin.Headers,
            origin.EventSnapshotPathTemplate,
            origin.EventClipPathTemplate);

    public static PlaneIngestWire ToWire(CameraPlaneIngest ingest) =>
        new(ToWire(ingest.Kind), ingest.Address?.OriginalString, ingest.Username, ingest.Password);

    public static PlaneIngestKindWire ToWire(CameraPlaneIngestKind kind) => kind switch
    {
        CameraPlaneIngestKind.Pull => PlaneIngestKindWire.Pull,
        CameraPlaneIngestKind.HostNegotiated => PlaneIngestKindWire.HostNegotiated,
        _ => throw new InvalidOperationException("The plane ingest kind is not one the protocol carries."),
    };

    public static CameraPlaneIngestKind ToSdk(PlaneIngestKindWire kind) => kind switch
    {
        PlaneIngestKindWire.Pull => CameraPlaneIngestKind.Pull,
        PlaneIngestKindWire.HostNegotiated => CameraPlaneIngestKind.HostNegotiated,
        _ => throw new InvalidOperationException("The plane ingest kind is not one the protocol carries."),
    };
}
