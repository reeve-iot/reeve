#pragma warning disable RWMACHINE001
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
}
