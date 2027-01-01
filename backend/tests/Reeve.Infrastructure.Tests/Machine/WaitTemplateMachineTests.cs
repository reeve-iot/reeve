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

        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "w", "Outcome").GetString().Should().Be("satisfied");
        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "w").At
            .Should().Be(ReeveMachineWorlds.T0.AddSeconds(15));
    }

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData(0)]
    [InlineData(2_500)]
    [InlineData(7_500)]
    [InlineData(13_000)]
    public async Task A_template_that_reads_the_time_ends_satisfied_when_its_wait_is_restarted(int restartedAfterMilliseconds)
    {
        var scenario = Scenario("template restarted", TimeSpan.FromSeconds(12), 20);
        var continuous = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        var parked = continuous.Steps.First(step => step.Image.Pending is RunImageWaiting);
        var restarted = scenario.Create();
        restarted.Clock.SetUtcNow(parked.At + TimeSpan.FromMilliseconds(restartedAfterMilliseconds));

        var run = await new MachineReferenceDriver(restarted).ResumeAsync(parked.Image, TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "w", "Outcome").GetString().Should().Be("satisfied");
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

    private static readonly GraphStep HelperWait = new("w", "WaitTemplate")
    {
        Config = new Dictionary<string, object?> { ["Expression"] = "expr:${helper.k} == \"hv\"", ["TimeoutSeconds"] = 20 },
    };

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_template_on_a_helper_followed_by_a_durable_sleep_finishes_at_every_cut()
    {
        var graph = MachineGraphs.Chain(
            HelperWait,
            new GraphStep("sleep", "WaitForDuration") { Config = new Dictionary<string, object?> { ["DurationMs"] = 5000 } },
            new GraphStep("after", "recording"));
        var options = ReeveMachineWorlds.HelperChangesAfter(TimeSpan.FromSeconds(12));
        var compiled = await ReeveMachineWorlds.CompileAsync(graph, options);
        MachineWorld Build(ReeveMachineEffects effects) => ReeveMachineWorlds.Build(compiled, effects, options);

        var cut = await MachineHarness.CutAnywhereAsync(new MachineScenario("template then sleep", () => Build(new ReeveMachineEffects())));
        var run = await new MachineReferenceDriver(Build(new ReeveMachineEffects())).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "w", "Outcome").GetString().Should().Be("satisfied");
        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "after").At
            .Should().Be(ReeveMachineWorlds.T0.AddSeconds(17));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_template_that_reads_a_helper_and_the_trigger_namespace_is_satisfied()
    {
        var graph = MachineGraphs.Chain(
            new GraphStep("w", "WaitTemplate")
            {
                Config = new Dictionary<string, object?>
                {
                    ["Expression"] = "expr:${helper.k} == \"hv\" && jsonPath(${trigger.door}, \"$\", \"String\") == \"open\"",
                    ["TimeoutSeconds"] = 20,
                },
            },
            new GraphStep("after", "recording"));
        var options = ReeveMachineWorlds.HelperChangesAfter(TimeSpan.FromSeconds(12)) with
        {
            TriggerId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            Envelope = new ReeveWorkflow.Core.Execution.TriggerEnvelope(ReeveMachineWorlds.T0, new Dictionary<string, object?> { ["door"] = "open" }),
        };
        var compiled = await ReeveMachineWorlds.CompileAsync(graph, options);

        var run = await new MachineReferenceDriver(ReeveMachineWorlds.Build(compiled, new ReeveMachineEffects(), options))
            .RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "w", "Outcome").GetString().Should().Be("satisfied");
        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "w").At.Should().Be(ReeveMachineWorlds.T0.AddSeconds(12));
    }
}
