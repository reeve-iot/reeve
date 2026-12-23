using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunExecutionCountTests
{
    private readonly GaugeOnly metrics = new();

    [Fact]
    public void A_run_told_to_execute_twice_is_counted_once_and_stops_once()
    {
        var count = new WorkflowRunExecutionCount(metrics);

        count.Executing();
        count.Executing();
        var whileExecuting = metrics.Gauge;
        count.NotExecuting();
        count.NotExecuting();

        whileExecuting.Should().Be(1);
        metrics.Gauge.Should().Be(0);
    }

    [Fact]
    public void A_run_that_executes_again_is_counted_again()
    {
        var count = new WorkflowRunExecutionCount(metrics);
        count.Executing();
        count.NotExecuting();

        count.Executing();

        metrics.Gauge.Should().Be(1);
    }

    [Fact]
    public void Closing_stops_counting_and_nothing_raises_the_gauge_afterwards()
    {
        var count = new WorkflowRunExecutionCount(metrics);
        count.Executing();

        count.Close();
        count.Executing();
        count.Close();

        metrics.Gauge.Should().Be(0);
    }

    private sealed class GaugeOnly : IWorkflowRunMetrics
    {
        public int Gauge { get; private set; }

        public void RunStartedExecuting() => Gauge++;

        public void RunStoppedExecuting() => Gauge--;

        public void RunFinished(string status, double durationSeconds) => throw new NotSupportedException();

        public void NodeFailed(string blockType, string policy, bool caught, string exceptionType) => throw new NotSupportedException();
    }
}
