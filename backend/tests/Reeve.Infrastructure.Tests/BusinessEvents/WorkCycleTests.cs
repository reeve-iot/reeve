using AwesomeAssertions;
using Reeve.Infrastructure.BusinessEvents;
using Xunit;

namespace Reeve.Infrastructure.Tests.BusinessEvents;

public sealed class WorkCycleTests
{
    [Fact]
    public void Asking_while_work_runs_owes_exactly_one_more_run()
    {
        var cycle = new WorkCycle();

        cycle.Ask().Should().BeTrue();
        cycle.Ask().Should().BeFalse();
        cycle.Ask().Should().BeFalse();

        cycle.Done().Should().BeTrue();
        cycle.Done().Should().BeFalse();
        cycle.Ask().Should().BeTrue();
    }

    [Fact]
    public void Stopped_work_starts_no_further_run()
    {
        var cycle = new WorkCycle();
        cycle.Ask();
        cycle.Ask();

        cycle.Stop();

        cycle.Done().Should().BeFalse();
        cycle.Ask().Should().BeFalse();
    }

    [Fact]
    public void A_pause_grows_to_five_minutes_and_stays_there() =>
        Enumerable.Range(0, 7).Select(failures => RetryPauses.After(failures).TotalSeconds)
            .Should().Equal(1, 5, 15, 60, 300, 300, 300);
}
