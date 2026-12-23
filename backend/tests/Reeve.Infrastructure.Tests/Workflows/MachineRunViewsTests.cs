#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Workflows;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows;

public sealed class MachineRunViewsTests
{
    [Fact]
    public void A_status_filter_picks_exactly_the_machine_runs_that_show_that_status()
    {
        foreach (var status in Enum.GetValues<WorkflowExecutionStateStatus>())
        {
            var filter = MachineRunViews.StatusesOf([status]);

            foreach (var row in EveryLifecycle())
            {
                var matches = filter.States.Contains(row.State)
                    || (row.ParkedKind is { } kind && filter.ParkedKinds.Contains(kind))
                    || (row.Outcome is { } outcome && filter.Outcomes.Contains(outcome));

                matches.Should().Be(
                    MachineRunViews.StatusOf(row) == status, $"of {row.State} {row.ParkedKind} {row.Outcome} filtered by {status}");
            }
        }
    }

    [Fact]
    public void A_status_no_machine_run_shows_filters_to_nothing_rather_than_to_everything()
    {
        var filter = MachineRunViews.StatusesOf([WorkflowExecutionStateStatus.Waiting]);

        filter.States.Should().BeEmpty();
        filter.ParkedKinds.Should().BeEmpty();
        filter.Outcomes.Should().BeEmpty();
    }

    private static IEnumerable<MachineRunRow> EveryLifecycle() =>
    [
        .. Enum.GetValues<MachineRunState>()
            .Where(state => state is not (MachineRunState.Parked or MachineRunState.Finished))
            .Select(state => Row(state, null, null)),
        .. Enum.GetValues<MachineRunParkedKind>().Select(kind => Row(MachineRunState.Parked, kind, null)),
        .. Enum.GetValues<MachineRunOutcome>().Select(outcome => Row(MachineRunState.Finished, null, outcome)),
    ];

    private static MachineRunRow Row(MachineRunState state, MachineRunParkedKind? kind, MachineRunOutcome? outcome) => new(
        Guid.NewGuid(), Guid.NewGuid(), state, kind, outcome, 1, 0, 1, Guid.NewGuid(), null,
        WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, DateTimeOffset.UnixEpoch, null, null);
}
