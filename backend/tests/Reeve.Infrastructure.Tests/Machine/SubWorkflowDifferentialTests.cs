#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using NSubstitute;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class SubWorkflowDifferentialTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static readonly Guid CalleeId = Guid.Parse("77777777-7777-7777-7777-777777777777");

    private static readonly Guid CalleeVersion = Guid.Parse("88888888-8888-8888-8888-888888888888");

    private static readonly GraphStep Call = new("call", "SubWorkflow")
    {
        Config = new Dictionary<string, object?> { ["WorkflowId"] = CalleeId.ToString("D") },
    };

    private static readonly GraphStep WaitInCallee = new("w", "WaitTemplate")
    {
        Config = new Dictionary<string, object?> { ["Expression"] = "expr:${helper.k} == \"hv\"", ["TimeoutSeconds"] = 20 },
    };

    private static async Task<DifferentialRun> RunAsync(string name, WorkflowDefinition callee, ReeveMachineWorldOptions options, bool cut)
    {
        var graph = MachineGraphs.Chain(Call, new GraphStep("after", "recording"));
        var world = options with { Callees = [new ReeveMachineCallee(CalleeId, CalleeVersion, callee)] };
        var compiled = await ReeveMachineWorlds.CompileAsync(graph, world);
        MachineWorld Build(ReeveMachineEffects effects) => ReeveMachineWorlds.Build(compiled, effects, world);

        var run = await ReeveMachineChecks.DifferentialAsync(name, Build);
        if (cut)
        {
            var cutReport = await MachineHarness.CutAnywhereAsync(new MachineScenario(name, () => Build(new ReeveMachineEffects())));
            cutReport.Cuts.Should().BeGreaterThan(0);
        }

        return run;
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_call_is_authorized_by_the_workflow_service_on_1x_and_by_the_link_gate_once_on_the_machine()
    {
        var run = await RunAsync("call", MachineGraphs.Chain(new GraphStep("inner", "recording")), new ReeveMachineWorldOptions(), cut: false);

        ReeveMachineChecks.AssertEngine(run.Report, calls: 1, parks: 0);
        run.Machine.Gate.Asked.Should().ContainSingle().Which.CalleeWorkflowId.Should().Be(CalleeId);
        run.Machine.Workflows.ReceivedCalls().Should().BeEmpty();
        run.OneX.Workflows.ReceivedCalls().Should().ContainSingle()
            .Which.GetArguments().Take(2).Should().Equal(ReeveMachineWorlds.Owner, CalleeId);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_wait_inside_the_callee_parks_the_callee_and_then_the_caller_on_1x_and_does_the_same_on_the_machine_at_every_cut()
    {
        var options = new ReeveMachineWorldOptions { Helpers = clock => new HelperTrueFrom(clock, TimeSpan.FromSeconds(12)) };

        var run = await RunAsync("call with a wait", MachineGraphs.Chain(WaitInCallee, new GraphStep("inner", "recording")), options, cut: true);

        ReeveMachineChecks.AssertEngine(run.Report, calls: 1, parks: 2);
    }
}
