using System.Buffers.Binary;
using AwesomeAssertions;
using Reeve.Infrastructure.Cameras;

namespace Reeve.Infrastructure.Tests.Cameras;

public sealed class Fmp4StreamReaderTests
{
    private const string AdvertisedContentType = "video/mp4; codecs=\"avc1.640029\"";
    private const int InitSegmentLength = 1113;

    private static byte[] Head() => File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "Cameras", "fixtures", "go2rtc-fmp4-head.bin"));

    [Fact]
    public void Waits_for_a_complete_moov()
    {
        var partial = Head().AsSpan(0, 600).ToArray();

        Fmp4StreamReader.TryRead(partial, AdvertisedContentType).Should().BeNull(
            "a caller reading a socket must keep reading rather than act on half a header");
    }

    [Fact]
    public void Prefers_the_codec_the_samples_actually_carry()
    {
        var head = Fmp4StreamReader.TryRead(Head(), AdvertisedContentType);

        head.Should().NotBeNull();
        head!.DescribesRealMedia.Should().BeTrue();
        head.MimeType.Should().Be("video/mp4; codecs=\"avc1.4d0032,mp4a.40.2\"");
    }

    [Fact]
    public void Rejects_both_untrustworthy_sources_as_the_first_choice()
    {
        var head = Fmp4StreamReader.TryRead(Head(), AdvertisedContentType)!;

        head.MimeType.Should().NotContain("avc1.640029", "the upstream advertises a profile it does not send");
        head.MimeType.Should().NotContain("avc1.42000a", "the container declares a placeholder track");
    }

    [Fact]
    public void Offers_the_disagreeing_sources_as_fallbacks()
    {
        var head = Fmp4StreamReader.TryRead(Head(), AdvertisedContentType)!;

        head.MimeTypes.Should().HaveCountGreaterThan(1);
        head.MimeTypes.Should().Contain(AdvertisedContentType);
        head.MimeTypes.Should().Contain(m => m.Contains("avc1.42000a"));
        head.MimeTypes.Should().NotContain("video/mp4",
            "MediaSource rejects a codec-less type, so offering one would only waste an attempt");
    }

    [Fact]
    public void Offers_a_video_only_candidate_before_giving_up_on_codecs()
    {
        var head = Fmp4StreamReader.TryRead(Head(), AdvertisedContentType)!;

        head.MimeTypes.Should().Contain("video/mp4; codecs=\"avc1.4d0032\"",
            "a browser that refuses the audio codec should still get a picture");
    }

    [Fact]
    public void Corrects_the_placeholder_dimensions_the_container_declares()
    {
        var head = Fmp4StreamReader.TryRead(Head(), AdvertisedContentType)!;
        var sampleEntry = IndexOf(head.InitSegment, "avc1");

        BinaryPrimitives.ReadUInt16BigEndian(head.InitSegment.AsSpan(sampleEntry + 4 + 24)).Should().Be(2688);
        BinaryPrimitives.ReadUInt16BigEndian(head.InitSegment.AsSpan(sampleEntry + 4 + 26)).Should().Be(1520);
    }

    [Fact]
    public void Corrects_the_track_header_dimensions_too()
    {
        var head = Fmp4StreamReader.TryRead(Head(), AdvertisedContentType)!;
        var trackHeader = IndexOf(head.InitSegment, "tkhd") + 4;

        BinaryPrimitives.ReadUInt32BigEndian(head.InitSegment.AsSpan(trackHeader + 76)).Should().Be(2688u << 16);
        BinaryPrimitives.ReadUInt32BigEndian(head.InitSegment.AsSpan(trackHeader + 80)).Should().Be(1520u << 16);
    }

    [Fact]
    public void Replaces_the_placeholder_parameter_sets_with_the_real_ones()
    {
        var head = Fmp4StreamReader.TryRead(Head(), AdvertisedContentType)!;
        var configuration = IndexOf(head.InitSegment, "avcC") + 4;

        head.InitSegment.AsSpan(configuration, 4).ToArray().Should().Equal([0x01, 0x4D, 0x00, 0x32]);
        Convert.ToHexString(head.InitSegment).Should().Contain("674D0032",
            "the SPS the samples carry must be the one the container advertises");
        Convert.ToHexString(head.InitSegment).Should().NotContain("6742000AF841A2",
            "the seven-byte placeholder SPS describes no real picture");
    }

    [Fact]
    public void Keeps_the_box_tree_consistent_after_growing_the_configuration()
    {
        var head = Fmp4StreamReader.TryRead(Head(), AdvertisedContentType)!;

        WalkBoxes(head.InitSegment, 0, head.InitSegment.Length);
    }

    [Fact]
    public void Reports_how_much_of_the_source_the_init_segment_replaces()
    {
        var head = Fmp4StreamReader.TryRead(Head(), AdvertisedContentType)!;

        head.SourceLength.Should().Be(InitSegmentLength,
            "the caller forwards everything after this verbatim");
        head.InitSegment.Length.Should().BeGreaterThan(InitSegmentLength,
            "the real parameter sets are longer than the placeholders they replace");
    }

    [Fact]
    public void Falls_back_to_the_container_when_no_sample_has_arrived()
    {
        var initOnly = Head().AsSpan(0, InitSegmentLength).ToArray();

        var head = Fmp4StreamReader.TryRead(initOnly, AdvertisedContentType)!;

        head.DescribesRealMedia.Should().BeFalse();
        head.MimeType.Should().Be("video/mp4; codecs=\"avc1.42000a,mp4a.40.2\"");
        head.InitSegment.Should().Equal(initOnly, "an untouched stream is better than a corrupted one");
    }

    [Fact]
    public void Ignores_an_upstream_content_type_that_names_no_codec()
    {
        var head = Fmp4StreamReader.TryRead(Head(), "video/mp4")!;

        head.MimeTypes.Should().OnlyHaveUniqueItems();
        head.MimeTypes[0].Should().Be("video/mp4; codecs=\"avc1.4d0032,mp4a.40.2\"");
    }

    [Theory]
    [InlineData("video/mp4")]
    [InlineData("text/html; codecs=\"whatever\"")]
    [InlineData("")]
    public void Repeats_no_upstream_content_type_that_is_not_a_usable_codec_string(string contentType)
    {
        var head = Fmp4StreamReader.TryRead(Head(), contentType)!;

        head.MimeTypes.Should().NotBeEmpty().And.OnlyContain(m => m.StartsWith("video/mp4; codecs=", StringComparison.Ordinal));
    }

    [Fact]
    public void Refuses_to_repeat_an_absurdly_long_content_type_back_to_the_browser()
    {
        var overlong = "video/mp4; codecs=\"" + new string('a', 500) + "\"";

        var head = Fmp4StreamReader.TryRead(Head(), overlong)!;

        head.MimeTypes.Should().NotContain(overlong);
    }

    [Fact]
    public void Answers_nothing_for_a_stream_that_is_not_fragmented_mp4()
    {
        Fmp4StreamReader.TryRead("not an mp4 at all, just bytes"u8, AdvertisedContentType).Should().BeNull();
    }

    private static int IndexOf(byte[] buffer, string boxType)
    {
        var needle = Convert.ToHexString(System.Text.Encoding.ASCII.GetBytes(boxType));
        var at = Convert.ToHexString(buffer).IndexOf(needle, StringComparison.Ordinal);
        at.Should().BeGreaterThanOrEqualTo(0, $"the fixture must contain a {boxType} box");
        return at / 2;
    }

    private static void WalkBoxes(byte[] buffer, int from, int to)
    {
        var offset = from;
        while (offset + 8 <= to)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset, 4));
            var type = System.Text.Encoding.ASCII.GetString(buffer, offset + 4, 4);
            size.Should().BeGreaterThanOrEqualTo(8, $"box {type} at {offset} declares an impossible size");
            (offset + size).Should().BeLessThanOrEqualTo(to, $"box {type} at {offset} overruns its parent");

            if (type is "moov" or "trak" or "mdia" or "minf" or "stbl")
            {
                WalkBoxes(buffer, offset + 8, offset + size);
            }
            else if (type is "stsd")
            {
                WalkBoxes(buffer, offset + 16, offset + size);
            }
            else if (type is "avc1" or "avc3")
            {
                WalkBoxes(buffer, offset + 8 + 78, offset + size);
            }

            offset += size;
        }

        offset.Should().Be(to, "a container's children must fill it exactly");
    }
}
