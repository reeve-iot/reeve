using AwesomeAssertions;
using Reeve.Infrastructure.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras;

public class CameraViewerSlotGateTests
{
    private static readonly Guid Camera = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly CameraViewerSlotGate gate = new();

    [Fact]
    public void A_viewer_over_the_limit_is_refused_until_another_leaves()
    {
        gate.TryAcquire(Camera, 2).Should().NotBeNull();
        var leaving = gate.TryAcquire(Camera, 2);
        gate.TryAcquire(Camera, 2).Should().BeNull();

        leaving!.Dispose();

        gate.TryAcquire(Camera, 2).Should().NotBeNull();
        gate.TryAcquire(Camera, 2).Should().BeNull();
    }

    [Fact]
    public void A_place_given_back_twice_is_freed_once()
    {
        gate.TryAcquire(Camera, 2).Should().NotBeNull();
        var leaving = gate.TryAcquire(Camera, 2);

        leaving!.Dispose();
        leaving.Dispose();

        gate.TryAcquire(Camera, 2).Should().NotBeNull();
        gate.TryAcquire(Camera, 2).Should().BeNull();
    }

    [Fact]
    public void Live_viewers_and_event_downloads_of_one_camera_are_counted_apart()
    {
        gate.TryAcquire(Camera, 1).Should().NotBeNull();

        gate.TryAcquire(Camera, 1, CameraSlotBudget.EventMedia).Should().NotBeNull();
        gate.TryAcquire(Camera, 1, CameraSlotBudget.EventMedia).Should().BeNull();
    }

    [Fact]
    public void Every_camera_has_a_limit_of_its_own()
    {
        gate.TryAcquire(Camera, 1).Should().NotBeNull();

        gate.TryAcquire(Guid.NewGuid(), 1).Should().NotBeNull();
    }

    [Fact]
    public void Viewers_arriving_together_never_pass_the_limit()
    {
        var granted = 0;

        Parallel.For(0, 1000, _ =>
        {
            if (gate.TryAcquire(Camera, 4) is not null)
            {
                Interlocked.Increment(ref granted);
            }
        });

        granted.Should().Be(4);
    }
}
