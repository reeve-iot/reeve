using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class ScriptTriggerChainMachineTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static readonly Guid A = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private static readonly Guid C = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    private static readonly ReeveWorkflow.Core.Model.WorkflowDefinition Graph = MachineGraphs.Chain(
        new GraphStep("w", "WaitTemplate")
        {
            Config = new Dictionary<string, object?> { ["Expression"] = "expr:${helper.k} == \"hv\"", ["TimeoutSeconds"] = 20 },
        },
        new GraphStep("probe", ScriptTriggerProbeBlock.TypeId));

    private static ReeveMachineWorldOptions Options(IReadOnlyList<Guid>? chain) =>
        ReeveMachineWorlds.HelperChangesAfter(TimeSpan.FromSeconds(12)) with
        {
            Mode = MachineLeafMode.Awaited,
            StartChain = chain,
            ExtraBlocks = [new ScriptTriggerProbeBlock(C)],
        };

    private static async Task<Func<ReeveMachineEffects, IReadOnlyList<Guid>?, MachineWorld>> WorldsAsync()
    {
        var compiled = await ReeveMachineWorlds.CompileAsync(Graph, Options(null), TestContext.Current.CancellationToken);
        return (effects, chain) => ReeveMachineWorlds.Build(compiled, effects, Options(chain));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_start_chain_reaches_the_script_trigger_after_a_park_newest_first_at_every_cut()
    {
        var world = await WorldsAsync();
        var worlds = new List<ReeveMachineEffects>();
        var scenario = new MachineScenario("script chain survives a park", () =>
        {
            var effects = new ReeveMachineEffects();
            worlds.Add(effects);
            return world(effects, [A, B]);
        });

        var cut = await MachineHarness.CutAnywhereAsync(scenario);

        cut.Cuts.Should().BeGreaterThan(0);
        var starts = worlds.SelectMany(effects => effects.Starter.Starts).ToList();
        starts.Should().NotBeEmpty().And.OnlyContain(start => start.Chain.SequenceEqual(new[] { C, B, A }));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_chain_of_ten_workflows_is_refused_by_depth_and_a_chain_that_holds_the_target_by_cycle()
    {
        var deep = Enumerable.Range(0, 10).Select(index => Guid.Parse($"dddddddd-dddd-dddd-dddd-{index:D12}")).ToList();

        var world = await WorldsAsync();

        var tooDeep = await new MachineReferenceDriver(world(new ReeveMachineEffects(), deep)).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        var cycle = await new MachineReferenceDriver(world(new ReeveMachineEffects(), [C, B])).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        tooDeep.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message.Should().Contain("maximum depth of 10");
        cycle.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message.Should().Contain("trigger cycle detected");
    }
}
