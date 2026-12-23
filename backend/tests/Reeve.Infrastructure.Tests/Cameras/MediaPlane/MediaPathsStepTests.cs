using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Maintenance;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public sealed class MediaPathsStepTests
{
    private readonly IMediaPlanePathSweep sweep = Substitute.For<IMediaPlanePathSweep>();

    [Fact]
    public async Task A_sweep_that_left_a_hold_behind_a_reader_asks_to_run_again()
    {
        sweep.SweepAsync(Arg.Any<CancellationToken>()).Returns(new MediaPlaneSweepOutcome(1, Pending: true));

        (await new MediaPathsStep(sweep).RunAsync(CancellationToken.None)).Should().BeOfType<StepOutcome.MoreToDo>();
    }

    [Fact]
    public async Task A_sweep_that_left_nothing_behind_is_done()
    {
        sweep.SweepAsync(Arg.Any<CancellationToken>()).Returns(new MediaPlaneSweepOutcome(1, Pending: false));

        (await new MediaPathsStep(sweep).RunAsync(CancellationToken.None)).Should().BeOfType<StepOutcome.Done>();
    }
}
