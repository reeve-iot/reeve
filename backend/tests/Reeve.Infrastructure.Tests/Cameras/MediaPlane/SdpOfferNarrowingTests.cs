using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class SdpOfferNarrowingTests
{
    private const string Head = "v=0\r\no=- 0 0 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\na=group:BUNDLE 0 1\r\n";

    private const string Video = "m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\na=rtpmap:96 H264/90000\r\n";

    private const string Audio =
        "m=audio 9 UDP/TLS/RTP/SAVPF 112 113 111\r\na=mid:1\r\n"
        + "a=rtpmap:112 multiopus/48000/3\r\na=fmtp:112 num_streams=2\r\n"
        + "a=rtpmap:113 multiopus/48000/4\r\na=fmtp:113 num_streams=2\r\n"
        + "a=rtpmap:111 opus/48000/2\r\na=rtcp-fb:111 transport-cc\r\n";

    [Fact]
    public void An_offer_a_camera_can_already_read_comes_back_unchanged()
    {
        var offer = Head + Video + "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=rtpmap:111 opus/48000/2\r\n";

        SdpOfferNarrowing.ForCamera(offer).Should().Be(offer);
    }

    [Fact]
    public void A_codec_no_camera_has_to_parse_is_taken_out_of_the_offer()
    {
        var narrowed = SdpOfferNarrowing.ForCamera(Head + Video + Audio);

        narrowed.Should().NotContain("multiopus");
        narrowed.Should().NotContain("a=fmtp:112");
        narrowed.Should().NotContain("a=fmtp:113");
        narrowed.Should().Contain("m=audio 9 UDP/TLS/RTP/SAVPF 111\r\n");
    }

    [Fact]
    public void What_the_camera_can_read_survives_the_narrowing()
    {
        var narrowed = SdpOfferNarrowing.ForCamera(Head + Video + Audio);

        narrowed.Should().Contain("a=rtpmap:111 opus/48000/2");
        narrowed.Should().Contain("a=rtcp-fb:111 transport-cc");
        narrowed.Should().Contain("m=video 9 UDP/TLS/RTP/SAVPF 96\r\n");
        narrowed.Should().Contain("a=group:BUNDLE 0 1");
    }

    [Fact]
    public void A_retransmission_of_a_dropped_payload_goes_with_it()
    {
        var audio = "m=audio 9 UDP/TLS/RTP/SAVPF 112 120 111\r\n"
            + "a=rtpmap:112 multiopus/48000/3\r\na=rtpmap:120 rtx/48000\r\na=fmtp:120 apt=112\r\n"
            + "a=rtpmap:111 opus/48000/2\r\n";

        var narrowed = SdpOfferNarrowing.ForCamera(Head + Video + audio);

        narrowed.Should().NotContain("a=fmtp:120 apt=112");
        narrowed.Should().Contain("m=audio 9 UDP/TLS/RTP/SAVPF 111\r\n");
    }

    [Fact]
    public void A_section_that_would_be_left_empty_is_not_touched()
    {
        var audio = "m=audio 9 UDP/TLS/RTP/SAVPF 112\r\na=rtpmap:112 multiopus/48000/3\r\n";

        SdpOfferNarrowing.ForCamera(Head + Video + audio).Should().Be(Head + Video + audio);
    }
}
