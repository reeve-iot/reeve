using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

internal static class CameraWireSamples
{
    public const string Marker = "camera-marker-value-8e2f";

    private static readonly Guid InstanceId = Guid.Parse("7c1e4a52-0d93-4b6f-8a27-3f5b9d6e1c80");

    private static readonly Guid SessionId = Guid.Parse("2b9d6c41-83a7-4e05-9c1f-6a4d8e3b7f12");

    public static SignalWire Signal(CameraSignalKindWire kind) =>
        new(kind, $"v=0 {Marker}", $"candidate:{Marker}", "0", 2, "viewer left", CameraEndReasonWire.IceFailed, "media-plane");

    public static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolPluginJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info)
            where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        var headers = new Dictionary<string, string> { ["x-token"] = Marker, ["accept"] = "image/jpeg" };
        var origin = new MediaOriginWire($"http://user:{Marker}@192.0.2.9:1984/", "/snapshot.jpg", "/stream.mp4", headers, "/events/{eventId}/snapshot.jpg", "/events/{eventId}/clip.mp4");
        var minimal = new MediaOriginWire("http://192.0.2.9:1984/", null, null, new Dictionary<string, string>(), null, null);

        Add("populated", new CameraSourceRequest(InstanceId, "cam-1"), json.CameraSourceRequest);
        Add("populated", origin, json.MediaOriginWire);
        Add("minimal", minimal, json.MediaOriginWire);
        Add("populated", new MediaOriginAnswer(origin), json.MediaOriginAnswer);
        Add("none", new MediaOriginAnswer(null), json.MediaOriginAnswer);
        foreach (var kind in Enum.GetValues<PlaneIngestKindWire>())
        {
            Add(kind.ToString(), new PlaneIngestWire(kind, kind == PlaneIngestKindWire.Pull ? $"rtsp://user:{Marker}@192.0.2.9:554/live" : null, kind == PlaneIngestKindWire.Pull ? "viewer" : null, kind == PlaneIngestKindWire.Pull ? Marker : null), json.PlaneIngestWire);
        }

        Add("populated", new PlaneIngestAnswer(new PlaneIngestWire(PlaneIngestKindWire.Pull, $"rtsp://192.0.2.9:554/live", "viewer", Marker)), json.PlaneIngestAnswer);
        Add("none", new PlaneIngestAnswer(null), json.PlaneIngestAnswer);

        var signal = Signal(CameraSignalKindWire.Answer);
        Add("populated", signal, json.SignalWire);
        foreach (var kind in Enum.GetValues<CameraSignalKindWire>())
        {
            Add(kind.ToString(), new CameraSignalRequest(InstanceId, SessionId, Signal(kind)), json.CameraSignalRequest);
        }

        foreach (var reason in Enum.GetValues<CameraEndReasonWire>())
        {
            Add(reason.ToString(), new SignalWire(CameraSignalKindWire.End, null, null, null, null, "hung up", reason, null), json.SignalWire);
            Add(reason.ToString(), new WebRtcOpenAnswer(false, reason, "device busy"), json.WebRtcOpenAnswer);
        }

        Add("opened", new WebRtcOpenAnswer(true, CameraEndReasonWire.Unknown, null), json.WebRtcOpenAnswer);
        Add("true", new CanNegotiateAnswer(true), json.CanNegotiateAnswer);
        Add("false", new CanNegotiateAnswer(false), json.CanNegotiateAnswer);
        Add("populated", new WebRtcOpenRequest(InstanceId, "cam-1", SessionId, Guid.Parse("00000000-0000-0000-0000-0000000000b1"), "backend-b"), json.WebRtcOpenRequest);
        Add("populated", new WebRtcSendRequest(InstanceId, SessionId, signal), json.WebRtcSendRequest);
        Add("populated", new WebRtcSessionRef(InstanceId, SessionId), json.WebRtcSessionRef);
        return entries;
    }
}
