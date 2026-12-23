using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Workflows.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunStopTests
{
    [Fact]
    public void A_drain_with_no_step_in_flight_ends_at_once()
    {
        using var stop = Stop(TimeSpan.FromHours(1));
        stop.StepStarted();
        stop.StepEnded();

        var drain = stop.DrainAsync(CancellationToken.None);

        drain.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task A_drain_waits_for_every_step_in_flight_and_cancels_none_that_ends_in_time()
    {
        using var stop = Stop(TimeSpan.FromHours(1));
        var first = stop.StepStarted();
        stop.StepStarted();

        var drain = stop.DrainAsync(CancellationToken.None);
        stop.StepEnded();
        var endedAfterOne = drain.IsCompleted;
        stop.StepEnded();
        await drain;

        endedAfterOne.Should().BeFalse();
        first.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_step_that_outlives_the_grace_is_cancelled_and_a_later_one_is_not()
    {
        using var stop = Stop(TimeSpan.FromMilliseconds(1));
        var outliving = stop.StepStarted();

        await stop.DrainAsync(CancellationToken.None);
        var later = stop.StepStarted();

        outliving.IsCancellationRequested.Should().BeTrue();
        later.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_drain_whose_stop_budget_is_spent_cancels_the_steps_in_flight()
    {
        using var stop = Stop(TimeSpan.FromHours(1));
        var step = stop.StepStarted();

        await stop.DrainAsync(new CancellationToken(canceled: true));

        step.IsCancellationRequested.Should().BeTrue();
    }

    private static WorkflowRunStop Stop(TimeSpan grace) =>
        new(Options.Create(new WorkflowRunGrainOptions { LeafStopGrace = grace }));
}
