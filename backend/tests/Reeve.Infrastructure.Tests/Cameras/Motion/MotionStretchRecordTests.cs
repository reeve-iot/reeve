using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.Motion;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class MotionStretchRecordTests
{
    private static readonly DateTimeOffset Onset = new(2026, 10, 10, 12, 0, 3, 250, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_record_reads_back_as_it_was_written(bool counted)
    {
        var written = new MotionStretchRecord(Guid.NewGuid(), Onset, counted ? MotionStretchMode.Counted : MotionStretchMode.Masked);

        MotionStretchRecord.TryDecode(written.Encode(), out var read).Should().BeTrue();

        read.Should().Be(written);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-stretch")]
    [InlineData("a|b|c")]
    [InlineData("00000000000000000000000000000001|-5|c")]
    [InlineData("00000000000000000000000000000001|1000|x")]
    [InlineData("00000000000000000000000000000001|1000|c|extra")]
    public void A_value_the_gate_did_not_write_is_not_a_stretch(string? value)
    {
        MotionStretchRecord.TryDecode(value, out _).Should().BeFalse();
    }
}
