using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class StartChainMachineTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static readonly Guid A = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private static readonly ReeveWorkflow.Core.Model.WorkflowDefinition Graph = MachineGraphs.Chain(
        new GraphStep("w", "WaitTemplate")
        {
            Config = new Dictionary<string, object?> { ["Expression"] = "expr:${helper.k} == \"hv\"", ["TimeoutSeconds"] = 20 },
        },
        new GraphStep("probe", ChainProbeBlock.TypeId));

    private static ReeveMachineWorldOptions Options() => ReeveMachineWorlds.HelperChangesAfter(TimeSpan.FromSeconds(12)) with
    {
        StartChain = [A, B],
        ExtraBlocks = [new ChainProbeBlock()],
    };

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_start_chain_reaches_a_block_after_a_park_newest_first_at_every_cut()
    {
        var compiled = await ReeveMachineWorlds.CompileAsync(Graph, Options(), TestContext.Current.CancellationToken);
        MachineWorld World() => ReeveMachineWorlds.Build(compiled, new ReeveMachineEffects(), Options());
        var scenario = new MachineScenario("start chain survives a park", World);

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(World()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "probe", "Chain").GetString().Should().Be($"{B},{A}");
    }
}
