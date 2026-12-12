using AwesomeAssertions;
using Reeve.Infrastructure.Cameras;

namespace Reeve.Infrastructure.Tests.Cameras;

public sealed class H264SequenceParameterSetReaderTests
{
    private const string RealCamera = "674D0032E90054017F42000007D2000138D008";

    private const string Go2RtcPlaceholder = "6742000AF841A2";

    [Fact]
    public void Reads_the_real_camera_parameters()
    {
        H264SequenceParameterSetReader.TryParse(Convert.FromHexString(RealCamera), out var sps).Should().BeTrue();

        sps.ProfileIdc.Should().Be(0x4D);
        sps.LevelIdc.Should().Be(50);
        sps.Width.Should().Be(2688);
        sps.Height.Should().Be(1520);
    }

    [Fact]
    public void Reads_the_placeholder_as_the_tiny_picture_it_describes()
    {
        H264SequenceParameterSetReader.TryParse(Convert.FromHexString(Go2RtcPlaceholder), out var sps)
            .Should().BeTrue();

        sps.Width.Should().Be(128);
        sps.Height.Should().Be(96);
    }

    [Theory]
    [InlineData("68EA8F20")]
    [InlineData("67")]
    [InlineData("")]
    public void Refuses_anything_that_is_not_a_sequence_parameter_set(string hex)
    {
        H264SequenceParameterSetReader.TryParse(Convert.FromHexString(hex), out _).Should().BeFalse();
    }

    [Fact]
    public void Survives_a_truncated_payload_without_throwing()
    {
        var truncated = Convert.FromHexString(RealCamera).AsSpan(0, 6).ToArray();

        H264SequenceParameterSetReader.TryParse(truncated, out _).Should().BeFalse();
    }

    private static byte[] Sps(byte profile, bool frameMbsOnly, int widthMacroblocks, int heightMapUnits, (int L, int R, int T, int B)? crop = null)
    {
        var bits = new List<bool>();
        void Bit(bool value) => bits.Add(value);
        void Ue(int value)
        {
            var code = value + 1;
            var length = 0;
            while ((code >> (length + 1)) > 0) length++;
            for (var i = 0; i < length; i++) bits.Add(false);
            for (var i = length; i >= 0; i--) bits.Add(((code >> i) & 1) == 1);
        }

        Ue(0);
        if (profile == 100)
        {
            Ue(1);
            Ue(0);
            Ue(0);
            Bit(false);
            Bit(false);
        }

        Ue(0);
        Ue(0);
        Ue(0);
        Ue(1);
        Bit(false);
        Ue(widthMacroblocks - 1);
        Ue(heightMapUnits - 1);
        Bit(frameMbsOnly);
        if (!frameMbsOnly) Bit(false);
        Bit(true);
        Bit(crop.HasValue);
        if (crop is { } c)
        {
            Ue(c.L);
            Ue(c.R);
            Ue(c.T);
            Ue(c.B);
        }

        Bit(true);
        while (bits.Count % 8 != 0) Bit(false);
        var payload = new byte[bits.Count / 8];
        for (var i = 0; i < bits.Count; i++)
            if (bits[i]) payload[i / 8] |= (byte)(0x80 >> (i % 8));
        return [0x67, profile, 0, 30, .. payload];
    }

    [Theory]
    [InlineData((byte)66, true, 120, 68, 1920, 1088)]
    [InlineData((byte)66, false, 120, 34, 1920, 1088)]
    [InlineData((byte)100, true, 80, 45, 1280, 720)]
    [InlineData((byte)100, false, 80, 23, 1280, 736)]
    public void Reads_the_picture_size_whether_or_not_the_frames_are_interlaced_and_for_the_high_profiles(
        byte profile, bool frameMbsOnly, int widthMacroblocks, int heightMapUnits, int width, int height)
    {
        H264SequenceParameterSetReader.TryParse(Sps(profile, frameMbsOnly, widthMacroblocks, heightMapUnits), out var sps).Should().BeTrue();

        sps.Width.Should().Be(width);
        sps.Height.Should().Be(height);
    }

    [Fact]
    public void Removes_the_cropped_edges_from_the_picture_size_in_chroma_units()
    {
        H264SequenceParameterSetReader.TryParse(Sps(66, true, 120, 68, (0, 0, 0, 4)), out var sps).Should().BeTrue();

        sps.Width.Should().Be(1920);
        sps.Height.Should().Be(1080);
    }

    [Fact]
    public void Removes_twice_the_cropped_rows_when_the_frames_are_interlaced()
    {
        H264SequenceParameterSetReader.TryParse(Sps(66, false, 120, 34, (0, 0, 0, 4)), out var sps).Should().BeTrue();

        sps.Height.Should().Be(1072);
    }
}
