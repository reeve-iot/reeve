#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class WaitTemplateDifferentialTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static readonly GraphStep Wait = new("w", "WaitTemplate")
    {
        Config = new Dictionary<string, object?> { ["Expression"] = "expr:${helper.k} == \"hv\"", ["TimeoutSeconds"] = 20 },
    };

    private static ReeveMachineWorldOptions Options(TimeSpan trueAfter) => new()
    {
        Helpers = clock => new HelperTrueFrom(clock, trueAfter),
    };

    private static async Task<(DifferentialRun Run, MachineDriveResult Reference)> RunAsync(string name, WorkflowDefinition graph, TimeSpan trueAfter, bool cut)
    {
        var options = Options(trueAfter);
        var compiled = await ReeveMachineWorlds.CompileAsync(graph, options);
        MachineWorld Build(ReeveMachineEffects effects) => ReeveMachineWorlds.Build(compiled, effects, options);

        var run = await ReeveMachineChecks.DifferentialAsync(name, Build);
        if (cut)
        {
            var cutReport = await MachineHarness.CutAnywhereAsync(new MachineScenario(name, () => Build(new ReeveMachineEffects())));
            cutReport.Cuts.Should().BeGreaterThan(0);
        }

        var reference = await new MachineReferenceDriver(Build(new ReeveMachineEffects())).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        return (run, reference);
    }

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData(12, "satisfied", 15)]
    [InlineData(86_400, "timed_out", 20)]
    public async Task A_template_on_a_helper_is_satisfied_or_times_out_the_same_way_on_both_sides(int trueAfterSeconds, string outcome, int finishedAtSeconds)
    {
        var graph = MachineGraphs.Chain(Wait, new GraphStep("after", "recording"));

        var (run, reference) = await RunAsync($"template {trueAfterSeconds}", graph, TimeSpan.FromSeconds(trueAfterSeconds), cut: false);

        ReeveMachineChecks.AssertEngine(run.Report, calls: 0, parks: 1);
        reference.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(reference, "w", "Outcome").GetString().Should().Be(outcome);
        reference.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "w").At
            .Should().Be(ReeveMachineWorlds.T0.AddSeconds(finishedAtSeconds));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_template_followed_by_a_durable_sleep_does_the_same_on_both_sides_at_every_cut()
    {
        var graph = MachineGraphs.Chain(
            Wait,
            new GraphStep("sleep", "WaitForDuration") { Config = new Dictionary<string, object?> { ["DurationMs"] = 5000 } },
            new GraphStep("after", "recording"));

        var (run, _) = await RunAsync("template then sleep", graph, TimeSpan.FromSeconds(12), cut: true);

        ReeveMachineChecks.AssertEngine(run.Report, calls: 0, parks: 1);
    }

    [Fact(Skip = "TriggerEnvelope.Terms is internal to ReeveWorkflow.Core, so an envelope with a payload cannot be built through the public API and the machine refuses its start.")]
    public Task A_template_that_reads_a_helper_and_the_trigger_namespace_is_satisfied_the_same_way_on_both_sides() => Task.CompletedTask;
}
