using AwesomeAssertions;
using NSubstitute;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class SubWorkflowMachineTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static readonly Guid CalleeId = Guid.Parse("77777777-7777-7777-7777-777777777777");

    private static readonly Guid CalleeVersion = Guid.Parse("88888888-8888-8888-8888-888888888888");

    private static MachineWorld World(ReeveMachineEffects effects) => ReeveMachineWorlds.Build(
        MachineGraphs.Chain(
            new GraphStep("call", "SubWorkflow") { Config = new Dictionary<string, object?> { ["WorkflowId"] = CalleeId.ToString("D") } },
            new GraphStep("after", "recording")),
        effects,
        new ReeveMachineWorldOptions
        {
            Callees = [new ReeveMachineCallee(CalleeId, CalleeVersion, MachineGraphs.Chain(new GraphStep("inner", "recording")))],
        });

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_call_is_authorized_by_the_link_gate_once_and_the_workflow_service_is_never_asked()
    {
        var scenario = new MachineScenario("sub workflow gate", () => World(new ReeveMachineEffects()));
        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var effects = new ReeveMachineEffects();

        var run = await new MachineReferenceDriver(World(effects)).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        effects.Gate.Asked.Should().ContainSingle().Which.CalleeWorkflowId.Should().Be(CalleeId);
        effects.Workflows.ReceivedCalls().Should().BeEmpty();
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_wait_inside_the_callee_parks_the_run_and_the_callee_and_caller_finish_at_every_cut()
    {
        var options = new ReeveMachineWorldOptions
        {
            Helpers = clock => new HelperTrueFrom(clock, TimeSpan.FromSeconds(12)),
            Callees =
            [
                new ReeveMachineCallee(CalleeId, CalleeVersion, MachineGraphs.Chain(
                    new GraphStep("w", "WaitTemplate")
                    {
                        Config = new Dictionary<string, object?> { ["Expression"] = "expr:${helper.k} == \"hv\"", ["TimeoutSeconds"] = 20 },
                    },
                    new GraphStep("inner", "recording"))),
            ],
        };
        var graph = MachineGraphs.Chain(
            new GraphStep("call", "SubWorkflow") { Config = new Dictionary<string, object?> { ["WorkflowId"] = CalleeId.ToString("D") } },
            new GraphStep("after", "recording"));
        var compiled = await ReeveMachineWorlds.CompileAsync(graph, options);
        MachineWorld Build(ReeveMachineEffects effects) => ReeveMachineWorlds.Build(compiled, effects, options);

        var run = await ReeveMachineChecks.RecordAsync("call with a wait", Build);
        var cut = await MachineHarness.CutAnywhereAsync(new MachineScenario("call with a wait", () => Build(new ReeveMachineEffects())));

        cut.Cuts.Should().BeGreaterThan(0);
        ReeveMachineChecks.ResumesInsideAWait(cut).Should().BeGreaterThan(0);
        run.Record.Outcome.Should().StartWith("completed:");
        run.Record.Steps.Should().Contain(step => step.Contains("call 0: w|WaitTemplate|", StringComparison.Ordinal) && step.Contains("satisfied", StringComparison.Ordinal))
            .And.Contain(step => step.Contains("call 0: inner|", StringComparison.Ordinal))
            .And.Contain(step => step.StartsWith("attempt 1: after|", StringComparison.Ordinal));
    }
}
