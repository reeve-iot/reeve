using AwesomeAssertions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class CameraWireTests
{
    [Fact]
    public void No_camera_record_prints_a_base_uri_a_header_value_an_address_or_a_credential()
    {
        var holders = new[] { typeof(MediaOriginWire), typeof(MediaOriginAnswer), typeof(PlaneIngestWire), typeof(PlaneIngestAnswer) };

        var printed = CameraWireSamples.Entries().Values.Where(entry => holders.Contains(entry.Value.GetType())).Select(entry => entry.Value.ToString()!).ToList();

        printed.Should().HaveCountGreaterThanOrEqualTo(holders.Length);
        printed.Should().OnlyContain(text => !text.Contains(CameraWireSamples.Marker, StringComparison.Ordinal) && !text.Contains("192.0.2.9", StringComparison.Ordinal) && !text.Contains("viewer", StringComparison.Ordinal));
        printed.Should().Contain(text => text.Contains("x-token", StringComparison.Ordinal) && text.Contains("SnapshotPath = set", StringComparison.Ordinal) && text.Contains("EventClipPathTemplate = set", StringComparison.Ordinal));
        printed.Should().Contain(text => text.Contains("Kind = HostNegotiated", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_plane_ingest_kind_of_the_sdk_has_a_mirror()
    {
        var sdk = Enum.GetValues<CameraPlaneIngestKind>();

        var mapped = sdk.Select(kind => CameraWireMapping.ToSdk(CameraWireMapping.ToWire(kind))).ToList();

        mapped.Should().Equal(sdk);
        Enum.GetNames<PlaneIngestKindWire>().Should().BeEquivalentTo(Enum.GetNames<CameraPlaneIngestKind>());
    }

    [Fact]
    public void A_media_origin_survives_the_mapping_to_the_wire_member_by_member()
    {
        var origin = new CameraMediaOrigin(new Uri("http://192.0.2.9:1984/base/"), "/snapshot.jpg", "/stream.mp4", new Dictionary<string, string> { ["x-token"] = "t" })
        {
            EventSnapshotPathTemplate = "/events/{eventId}/snapshot.jpg",
            EventClipPathTemplate = "/events/{eventId}/clip.mp4",
        };

        var wire = CameraWireMapping.ToWire(origin);

        wire.BaseUri.Should().Be("http://192.0.2.9:1984/base/");
        wire.SnapshotPath.Should().Be(origin.SnapshotPath);
        wire.MseStreamPath.Should().Be(origin.MseStreamPath);
        wire.Headers.Should().BeEquivalentTo(origin.Headers);
        wire.EventSnapshotPathTemplate.Should().Be(origin.EventSnapshotPathTemplate);
        wire.EventClipPathTemplate.Should().Be(origin.EventClipPathTemplate);
    }

    [Fact]
    public void No_signal_record_prints_an_sdp_or_a_candidate()
    {
        var holders = new[] { typeof(SignalWire), typeof(WebRtcSendRequest), typeof(CameraSignalRequest) };

        var printed = CameraWireSamples.Entries().Values.Where(entry => holders.Contains(entry.Value.GetType())).Select(entry => entry.Value.ToString()!).ToList();

        printed.Should().HaveCountGreaterThanOrEqualTo(holders.Length);
        printed.Should().OnlyContain(text => !text.Contains(CameraWireSamples.Marker, StringComparison.Ordinal) && !text.Contains("viewer left", StringComparison.Ordinal) && !text.Contains("media-plane", StringComparison.Ordinal));
        printed.Should().OnlyContain(text => text.Contains("Kind = ", StringComparison.Ordinal) && text.Contains("EndReason = ", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_signal_kind_and_end_reason_of_the_sdk_has_a_mirror()
    {
        var kinds = Enum.GetValues<CameraSignalKind>();
        var reasons = Enum.GetValues<CameraEndReason>();

        kinds.Select(kind => CameraWireMapping.ToSdk(CameraWireMapping.ToWire(kind))).Should().Equal(kinds);
        reasons.Select(reason => CameraWireMapping.ToSdk(CameraWireMapping.ToWire(reason))).Should().Equal(reasons);
        Enum.GetNames<CameraSignalKindWire>().Should().BeEquivalentTo(Enum.GetNames<CameraSignalKind>());
        Enum.GetNames<CameraEndReasonWire>().Should().BeEquivalentTo(Enum.GetNames<CameraEndReason>());
    }

    [Fact]
    public void A_signal_survives_the_mapping_to_the_wire_and_back_member_by_member()
    {
        var signal = new CameraSignal(CameraSignalKind.Answer, "sdp", "candidate", "0", 3, "reason", CameraEndReason.Busy) { Via = CameraAnswerVia.MediaPlane };

        var wire = CameraWireMapping.ToWire(signal);
        var back = CameraWireMapping.ToSdk(wire);

        wire.Should().Be(new SignalWire(CameraSignalKindWire.Answer, "sdp", "candidate", "0", 3, "reason", CameraEndReasonWire.Busy, CameraAnswerVia.MediaPlane));
        back.Should().Be(signal);
    }
}
