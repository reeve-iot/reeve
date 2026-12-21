#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class WaitTemplateMachineTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static GraphStep Wait(int timeoutSeconds) => new("w", "WaitTemplate")
    {
        Config = new Dictionary<string, object?>
        {
            ["Expression"] = "expr:${probe.on}",
            ["TimeoutSeconds"] = timeoutSeconds,
        },
    };

    private static MachineScenario Scenario(string name, TimeSpan flipsAfter, int timeoutSeconds) => new(name, () =>
        ReeveMachineWorlds.Build(
            MachineGraphs.Chain(Wait(timeoutSeconds), new GraphStep("after", "recording")),
            new ReeveMachineEffects(),
            new ReeveMachineWorldOptions { Namespaces = clock => ReeveMachineProbes.TrueAfter(clock, flipsAfter) }));

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_template_that_turns_true_before_the_timeout_is_satisfied_at_the_first_recheck_after_it_turned()
    {
        var scenario = Scenario("template satisfied", TimeSpan.FromSeconds(12), 20);

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        ReeveMachineChecks.ResumesInsideAWait(cut).Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "w", "Outcome").GetString().Should().Be("satisfied");
        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "w").At
            .Should().Be(ReeveMachineWorlds.T0.AddSeconds(15));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_template_that_never_turns_true_times_out_after_exactly_the_timeout_seconds()
    {
        var scenario = Scenario("template timed out", TimeSpan.FromDays(1), 20);

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        ReeveMachineChecks.ResumesInsideAWait(cut).Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "w", "Outcome").GetString().Should().Be("timed_out");
        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "w").At
            .Should().Be(ReeveMachineWorlds.T0.AddSeconds(20));
    }
}
