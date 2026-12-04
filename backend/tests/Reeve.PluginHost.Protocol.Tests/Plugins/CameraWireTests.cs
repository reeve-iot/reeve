using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class CameraWireTests
{
    public static TheoryData<string> Records => new(CameraWireSamples.Entries().Keys.OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Records))]
    public void Every_camera_record_round_trips(string name)
    {
        var (value, info) = CameraWireSamples.Entries()[name];

        var written = JsonSerializer.Serialize(value, info);

        var read = JsonSerializer.Deserialize(written, info);

        read.Should().BeOfType(value.GetType());
        JsonSerializer.Serialize(read, info).Should().Be(written);
    }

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
}
