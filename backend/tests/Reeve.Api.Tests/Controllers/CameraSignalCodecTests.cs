using Reeve.Application.Cameras.MediaPlane;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Api.Controllers;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public class CameraSignalCodecTests
{
    private static JsonElement Root(string json) => JsonDocument.Parse(json).RootElement;

    private static string Formatted(CameraSignal signal) => CameraSignalCodec.Format(signal);

    [Fact]
    public void Announces_no_relay_and_a_direct_policy()
    {
        var json = Root(CameraSignalCodec.FormatIceServers());

        json.GetProperty("type").GetString().Should().Be("ice-servers");
        json.GetProperty("iceServers").EnumerateArray().Should().BeEmpty();
        json.GetProperty("iceTransportPolicy").GetString().Should().Be("all");
    }

    [Fact]
    public void Announces_viewer_stun_urls_as_rtc_ice_server_objects()
    {
        var json = Root(CameraSignalCodec.FormatIceServers(
            new ViewerIceServers([new RTCIceServer(["stun:one.test:3478", "stuns:two.test:5349"])], "all")));

        json.GetProperty("iceServers").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("urls").EnumerateArray().Select(url => url.GetString())
            .Should().ContainInOrder("stun:one.test:3478", "stuns:two.test:5349");
    }

    [Fact]
    public void Formats_an_answer_from_the_camera()
    {
        var json = Root(Formatted(new CameraSignal(CameraSignalKind.Answer, Sdp: "v=0 marker")));

        json.GetProperty("type").GetString().Should().Be("answer");
        json.GetProperty("sdp").GetString().Should().Be("v=0 marker");
    }

    [Fact]
    public void An_answer_nobody_stamped_came_from_the_camera_itself()
    {
        var json = Root(Formatted(new CameraSignal(CameraSignalKind.Answer, Sdp: "v=0 marker")));

        json.GetProperty("via").GetString().Should().Be("camera");
    }

    [Fact]
    public void An_answer_the_plane_produced_says_which_hop_it_was()
    {
        var json = Root(Formatted(
            new CameraSignal(CameraSignalKind.Answer, Sdp: "v=0 marker") { Via = CameraAnswerVia.MediaPlane }));

        json.GetProperty("via").GetString().Should().Be("media-plane");
    }

    [Theory]
    [InlineData(CameraSignalKind.Candidate)]
    [InlineData(CameraSignalKind.End)]
    public void Only_an_answer_names_a_hop(CameraSignalKind kind)
    {
        var json = Root(Formatted(new CameraSignal(kind, Candidate: "candidate:1 marker", Reason: "gone")
        {
            Via = CameraAnswerVia.MediaPlane,
        }));

        json.TryGetProperty("via", out _).Should().BeFalse();
    }

    [Fact]
    public void Formats_a_candidate_with_the_fields_that_place_it()
    {
        var json = Root(Formatted(new CameraSignal(
            CameraSignalKind.Candidate, Candidate: "candidate:1 marker", SdpMid: "0", SdpMLineIndex: 3)));

        json.GetProperty("type").GetString().Should().Be("candidate");
        json.GetProperty("candidate").GetString().Should().Be("candidate:1 marker");
        json.GetProperty("sdpMid").GetString().Should().Be("0");
        json.GetProperty("sdpMLineIndex").GetInt32().Should().Be(3);
    }

    [Fact]
    public void Formats_an_end_with_the_reason_the_camera_gave()
    {
        var json = Root(Formatted(new CameraSignal(CameraSignalKind.End, Reason: "no encoder free")));

        json.GetProperty("type").GetString().Should().Be("end");
        json.GetProperty("reason").GetString().Should().Be("no encoder free");
    }

    [Fact]
    public void Reads_the_viewers_offer()
    {
        var signal = CameraSignalCodec.Parse("""{"type":"offer","sdp":"v=0 marker"}""");

        signal.Should().NotBeNull();
        signal!.Kind.Should().Be(CameraSignalKind.Offer);
        signal.Sdp.Should().Be("v=0 marker");
    }

    [Fact]
    public void Reads_a_trickled_candidate()
    {
        var signal = CameraSignalCodec.Parse(
            """{"type":"candidate","candidate":"candidate:1 marker","sdpMid":"0","sdpMLineIndex":2}""");

        signal.Should().NotBeNull();
        signal!.Kind.Should().Be(CameraSignalKind.Candidate);
        signal.Candidate.Should().Be("candidate:1 marker");
        signal.SdpMid.Should().Be("0");
        signal.SdpMLineIndex.Should().Be(2);
    }

    [Theory]
    [InlineData("candidate:one\r\na=ice-pwd:injected")]
    [InlineData("candidate:one\na=candidate:two")]
    public void Refuses_a_candidate_that_is_not_one_candidate_line(string candidate)
    {
        var payload = JsonSerializer.Serialize(new { type = "candidate", candidate });

        CameraSignalCodec.Parse(payload).Should().BeNull();
    }

    [Theory]
    [InlineData("candidate:1 1 udp 2113937151 7f1c0a3e-1b2c-4d5e-8f90-a1b2c3d4e5f6.local 54321 typ host")]
    public void Passes_a_safe_single_line_candidate_through_unchanged(string candidate)
    {
        var payload = JsonSerializer.Serialize(new { type = "candidate", candidate });

        CameraSignalCodec.Parse(payload)!.Candidate.Should().Be(candidate);
    }

    [Fact]
    public void Refuses_a_candidate_longer_than_a_candidate_line_can_be()
    {
        var payload = JsonSerializer.Serialize(new { type = "candidate", candidate = "candidate:" + new string('x', 1024) });

        CameraSignalCodec.Parse(payload).Should().BeNull();
    }

    [Fact]
    public void Reads_a_viewer_hanging_up()
    {
        CameraSignalCodec.Parse("""{"type":"end"}""")!.Kind.Should().Be(CameraSignalKind.End);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("""{"sdp":"v=0"}""")]
    [InlineData("""{"type":"webrtc/offer","sdp":"v=0"}""")]
    [InlineData("""{"type":42}""")]
    public void Refuses_anything_it_does_not_recognise(string payload)
    {
        CameraSignalCodec.Parse(payload).Should().BeNull();
    }

    [Fact]
    public void Refuses_an_ice_servers_message_from_the_client()
    {
        CameraSignalCodec.Parse("""{"type":"ice-servers","iceServers":[]}""").Should().BeNull();
    }

    [Fact]
    public void Refuses_a_keepalive_from_the_client()
    {
        CameraSignalCodec.Parse(CameraSignalCodec.FormatKeepAlive()).Should().BeNull();
    }

    [Fact]
    public void Reads_the_host_side_viewer_outcome_without_turning_it_into_a_camera_signal()
    {
        var outcome = CameraSignalCodec.ParseOutcome(
            """{"type":"outcome","result":"connected","pair":"stun"}""");

        outcome.Should().BeEquivalentTo(new { Result = ViewerIceResult.Connected, Pair = (ViewerIcePair?)ViewerIcePair.Stun, IceConnected = (bool?)null });
        CameraSignalCodec.Parse(
            """{"type":"outcome","result":"connected","pair":"stun"}""").Should().BeNull();
    }

    [Fact]
    public void Reads_the_no_fallback_outcome_as_a_host_message()
    {
        var outcome = CameraSignalCodec.ParseOutcome(
            """{"type":"outcome","result":"no-fallback","iceConnected":false}""");

        outcome.Should().NotBeNull();
        outcome!.Result.Should().Be(ViewerIceResult.NoFallback);
        outcome.Pair.Should().BeNull();
        outcome.IceConnected.Should().BeFalse();
        CameraSignalCodec.Parse(
            """{"type":"outcome","result":"no-fallback","iceConnected":false}""").Should().BeNull();
    }


    [Theory]
    [InlineData("address:192.0.2.1")]
    [InlineData("unknown")]
    public void Refuses_outcomes_with_an_unclassified_pair(string pair)
    {
        CameraSignalCodec.ParseOutcome($"{{\"type\":\"outcome\",\"result\":\"connected\",\"pair\":\"{pair}\"}}")
            .Should().BeNull();
    }

    [Fact]
    public void Refuses_a_pair_on_a_non_connected_outcome()
    {
        CameraSignalCodec.ParseOutcome(
            """{"type":"outcome","result":"fell-back","pair":"stun"}""").Should().BeNull();
    }

    [Fact]
    public void Refuses_an_unknown_outcome_result()
    {
        CameraSignalCodec.ParseOutcome(
            """{"type":"outcome","result":"other"}""").Should().BeNull();
    }

    [Theory]
    [InlineData("""{"type":"offer","sdp":"\ud800"}""")]
    [InlineData("""{"type":"offer","sdp":"\udfff"}""")]
    [InlineData("""{"type":"\ud800"}""")]
    [InlineData("""{"type":"candidate","candidate":"\udc00"}""")]
    [InlineData("""{"type":"candidate","candidate":"c","sdpMid":"\ud800"}""")]
    [InlineData("""{"type":"end","reason":"\ud800"}""")]
    public void Refuses_a_lone_surrogate_rather_than_throwing(string payload)
    {
        CameraSignalCodec.Parse(payload).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"type":"offer"}""")]
    [InlineData("""{"type":"offer","sdp":""}""")]
    [InlineData("""{"type":"answer","sdp":"   "}""")]
    [InlineData("""{"type":"candidate"}""")]
    public void Refuses_a_signal_that_carries_nothing(string payload)
    {
        CameraSignalCodec.Parse(payload).Should().BeNull();
    }
}
