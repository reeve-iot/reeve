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
}
