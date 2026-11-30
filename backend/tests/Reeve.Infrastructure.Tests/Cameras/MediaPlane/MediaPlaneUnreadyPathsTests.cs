using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneUnreadyPathsTests
{
    [Fact]
    public void A_give_up_holds_for_the_cooldown_and_then_lapses()
    {
        var clock = new StepClock();
        var unready = new MediaPlaneUnreadyPaths(clock);

        unready.GaveUp("cam-1");
        clock.Advance(MediaPlaneUnreadyPaths.Cooldown - TimeSpan.FromMilliseconds(1));
        var inside = unready.GaveUpRecently("cam-1");
        clock.Advance(TimeSpan.FromMilliseconds(1));

        inside.Should().BeTrue();
        unready.GaveUpRecently("cam-1").Should().BeFalse();
    }

    [Fact]
    public void A_path_becoming_ready_clears_its_give_up_without_touching_another_path()
    {
        var unready = new MediaPlaneUnreadyPaths(new StepClock());
        unready.GaveUp("cam-1");
        unready.GaveUp("cam-2");

        unready.Ready("cam-1");

        unready.GaveUpRecently("cam-1").Should().BeFalse();
        unready.GaveUpRecently("cam-2").Should().BeTrue();
    }
}
