using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Cameras.Motion;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class CameraMotionReaderTests
{
    private readonly FakeMotionCluster cluster = new();

    [Fact]
    public async Task Only_the_cameras_with_counted_motion_are_returned()
    {
        Guid moving = Guid.NewGuid(), still = Guid.NewGuid();
        cluster.Of(moving).IsCountedAsync().Returns(true);
        cluster.Of(still).IsCountedAsync().Returns(false);

        var counted = await new CameraMotionReader(cluster).ReadCountedAsync([moving, still, moving], CancellationToken.None);

        counted.Should().Equal(moving);
    }

    [Fact]
    public async Task A_grain_that_does_not_answer_fails_the_read_instead_of_reading_as_no_motion()
    {
        var camera = Guid.NewGuid();
        cluster.Of(camera).IsCountedAsync().ThrowsAsync(new TimeoutException());

        var read = () => new CameraMotionReader(cluster).ReadCountedAsync([camera], CancellationToken.None);

        await read.Should().ThrowAsync<TimeoutException>();
    }
}
