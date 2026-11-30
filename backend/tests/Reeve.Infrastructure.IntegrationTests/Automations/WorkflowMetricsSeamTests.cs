using System.Reflection;
using AwesomeAssertions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

public sealed class WorkflowMetricsSeamTests : IDisposable
{
    private readonly List<IDisposable> probes = [];

    public void Dispose()
    {
        foreach (var probe in probes) probe.Dispose();
    }

    [Fact]
    public void Every_kind_the_engine_resolves_reaches_the_counter_under_Reeves_own_label()
    {
        var (metrics, probe) = TestDomainMetrics.CreateProbed();
        probes.Add(probe);
        var seam = new ReeveWorkflowMetrics(metrics);

        foreach (var kind in Enum.GetValues<WorkflowSuspensionKind>())
            seam.RecordSuspensionResolved(kind.ToString(), WorkflowRunStatusLabels.Succeeded, 1);

        probe.Resolved.Select(entry => entry.Kind).Should().BeEquivalentTo(
            DomainMetrics.SuspensionKindLabel.All);
    }

    [Fact]
    public void A_kind_this_map_has_never_heard_of_is_dropped_rather_than_exported_under_its_enum_name()
    {
        var (metrics, probe) = TestDomainMetrics.CreateProbed();
        probes.Add(probe);

        new ReeveWorkflowMetrics(metrics)
            .RecordSuspensionResolved("WaitForSomethingTheLibraryAddedLater", WorkflowRunStatusLabels.Succeeded, 1);

        probe.Resolved.Should().BeEmpty(
            "a label value outside the closed set is a new series on every panel keyed on it");
    }

    [Fact]
    public void Every_wake_outcome_the_engine_declares_reaches_the_wake_counter()
    {
        var (metrics, probe) = TestDomainMetrics.CreateProbed();
        probes.Add(probe);
        var seam = new ReeveWorkflowMetrics(metrics);
        var declared = typeof(WorkflowSuspensionWakeOutcomes)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToList();

        foreach (var outcome in declared)
            seam.RecordSuspensionWake(outcome);

        probe.Wakes.Should().Equal(declared);
        probe.Wakes.Should().BeEquivalentTo(DomainMetrics.SuspensionWakeOutcomeLabel.All);
    }

    [Fact]
    public void A_wake_outcome_this_map_has_never_heard_of_is_dropped()
    {
        var (metrics, probe) = TestDomainMetrics.CreateProbed();
        probes.Add(probe);

        new ReeveWorkflowMetrics(metrics).RecordSuspensionWake("something_the_library_added_later");

        probe.Wakes.Should().BeEmpty("a label value outside the closed set is a new series on every panel keyed on it");
    }

    [Fact]
    public void Reeves_sleep_outcome_labels_are_spelled_the_way_the_engine_spells_them()
    {
        DomainMetrics.SuspensionOutcomeLabel.Succeeded.Should().Be(WorkflowRunStatusLabels.Succeeded);
        DomainMetrics.SuspensionOutcomeLabel.Failed.Should().Be(WorkflowRunStatusLabels.Failed);
        DomainMetrics.SuspensionOutcomeLabel.Cancelled.Should().Be(WorkflowRunStatusLabels.Cancelled);
        DomainMetrics.SuspensionOutcomeLabel.TimedOut.Should().Be(WorkflowRunStatusLabels.TimedOut);
    }

    [Fact]
    public void A_recovery_pass_that_claimed_nothing_is_recorded_as_a_pass()
    {
        var (metrics, probe) = TestDomainMetrics.CreateRecoveryProbed();
        probes.Add(probe);
        var seam = new ReeveWorkflowMetrics(metrics);

        seam.RecordRecoveryClaim(0);
        seam.RecordRecoveryClaim(3);

        probe.Claims.Should().Equal(0, 3);
    }

    [Fact]
    public void Every_reason_the_library_ends_a_recovered_run_with_reaches_the_counter_under_Reeves_own_label()
    {
        var (metrics, probe) = TestDomainMetrics.CreateRecoveryProbed();
        probes.Add(probe);
        var seam = new ReeveWorkflowMetrics(metrics);

        var reasons = typeof(WorkflowRecoveryEndingReasons)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToList();
        foreach (var reason in reasons)
            seam.RecordRecoveryEnding(reason);

        probe.Endings.Should().Equal(reasons,
            "every reason reaches the counter, spelled as the run's audit entry spells it");
    }

    [Fact]
    public void A_recovery_reason_outside_the_closed_set_is_dropped_rather_than_exported()
    {
        var (metrics, probe) = TestDomainMetrics.CreateRecoveryProbed();
        probes.Add(probe);

        new ReeveWorkflowMetrics(metrics)
            .RecordRecoveryEnding(WorkflowRecoveryEndingReasons.NotIdempotent + ": node-7");

        probe.Endings.Should().BeEmpty(
            "a label value outside the closed set is a new series on every panel keyed on it");
    }
}
