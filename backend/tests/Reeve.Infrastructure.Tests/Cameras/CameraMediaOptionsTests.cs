using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras;

public class CameraMediaOptionsTests
{
    [Fact]
    public void Defaults_to_three_viewers_and_a_few_seconds_for_a_snapshot()
    {
        var options = new CameraMediaOptions();

        options.MaxViewers.Should().Be(3);
        options.SnapshotTimeout.Should().Be(TimeSpan.FromSeconds(5));
        options.EventClipTimeout.Should().Be(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void Takes_the_operator_at_their_word()
    {
        var options = new CameraMediaOptions
        {
            MaxViewersPerCamera = 8, SnapshotTimeoutSeconds = 2, EventClipTimeoutSeconds = 120,
        };

        options.MaxViewers.Should().Be(8);
        options.SnapshotTimeout.Should().Be(TimeSpan.FromSeconds(2));
        options.EventClipTimeout.Should().Be(TimeSpan.FromSeconds(120));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Reads_a_non_positive_setting_as_unset(int value)
    {
        var options = new CameraMediaOptions
        {
            MaxViewersPerCamera = value, SnapshotTimeoutSeconds = value, EventClipTimeoutSeconds = value,
        };

        options.MaxViewers.Should().Be(3);
        options.SnapshotTimeout.Should().Be(TimeSpan.FromSeconds(5));
        options.EventClipTimeout.Should().Be(TimeSpan.FromSeconds(60));
    }
}
