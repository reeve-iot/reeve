using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Workflows;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;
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

    [Fact]
    public async Task A_queued_run_shows_no_block_although_its_first_one_is_stored_as_started()
    {
        var image = await ImageWithItsFirstBlockStartedAsync();

        var queued = MachineRunViews.ToDetailRow(Row(MachineRunState.Queued, null, null), image, null, 1);
        var running = MachineRunViews.ToDetailRow(Row(MachineRunState.Running, null, null), image, null, 1);

        queued.CurrentBlockPath.Should().BeEmpty();
        running.CurrentBlockPath.Should().Be("a");
    }

    private static async Task<RunImage> ImageWithItsFirstBlockStartedAsync()
    {
        var clock = TimeProvider.System;
        var options = new WorkflowGraphExecutorOptions { TimeProvider = clock };
        var blocks = new RegisteredWorkflowBlocks([new RecordingBlock(new RecordingLedger(), idempotent: true)]);
        var compiled = MachineCompiledWorkflow.Compile(
            MachineGraphs.Chain(new GraphStep("a", RecordingBlock.DefaultTypeId)),
            new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty);
        var linked = await compiled.LinkStartAsync(
            MachineLinkGates.AllowAll, new MachineLinkStartChecks(blocks, options, clock.GetUtcNow()), CancellationToken.None);
        var runner = new MachineLeafRunner(
            blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, options, TimeSpan.FromSeconds(5), null, compiled.Compilation);
        var policy = runner.PolicyFor(linked.Program);
        var started = MachineCore.Start(
            linked, policy, new MachineRunStart(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, object?>(), null, null, [], null, null),
            clock.GetUtcNow());
        var admission = MachineRunAdmissions.Of(
            started, linked.Program, policy,
            new MachineRunColumns(Guid.NewGuid(), null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true));
        return RunImageSerializer.Deserialize(admission.Image);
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
