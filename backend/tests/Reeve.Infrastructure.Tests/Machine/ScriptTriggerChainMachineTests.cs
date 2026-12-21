#pragma warning disable RWMACHINE001
using System.Collections.Immutable;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Scripting;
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
            Config = new Dictionary<string, object?> { ["Expression"] = "expr:${probe.on}", ["TimeoutSeconds"] = 20 },
        },
        new GraphStep("probe", ScriptTriggerProbeBlock.TypeId));

    private static MachineWorld World(ReeveMachineEffects effects, IReadOnlyList<Guid>? chain) => ReeveMachineWorlds.Build(
        Graph,
        effects,
        new ReeveMachineWorldOptions
        {
            Mode = MachineLeafMode.Awaited,
            StartChain = chain,
            ExtraBlocks = [new ScriptTriggerProbeBlock(C)],
            Namespaces = clock => ReeveMachineProbes.TrueAfter(clock, TimeSpan.FromSeconds(12)),
        });

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_start_chain_reaches_the_script_trigger_after_a_park_newest_first_at_every_cut()
    {
        var worlds = new List<ReeveMachineEffects>();
        var scenario = new MachineScenario("script chain survives a park", () =>
        {
            var effects = new ReeveMachineEffects();
            worlds.Add(effects);
            return World(effects, [A, B]);
        });

        var cut = await MachineHarness.CutAnywhereAsync(scenario);

        cut.Cuts.Should().BeGreaterThan(0);
        var starts = worlds.SelectMany(effects => effects.Starter.Starts).ToList();
        starts.Should().NotBeEmpty().And.OnlyContain(start => start.Chain.SequenceEqual(new[] { C, B, A }));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task The_1x_engine_with_an_ambient_chain_and_the_machine_with_a_start_chain_give_the_script_trigger_the_same_chain()
    {
        var probeOnly = MachineGraphs.Chain(new GraphStep("probe", ScriptTriggerProbeBlock.TypeId));

        var run = await ScriptHostServices.WithTriggerChainAsync(
            ImmutableStack.CreateRange([A, B]),
            () => ReeveMachineChecks.DifferentialAsync(
                "ambient chain",
                effects => ReeveMachineWorlds.Build(
                    probeOnly, effects, new ReeveMachineWorldOptions { Mode = MachineLeafMode.Awaited, ExtraBlocks = [new ScriptTriggerProbeBlock(C)] })));

        run.OneX.Starter.Starts.Should().ContainSingle().Which.Chain.Should().Equal(C, B, A);

        var started = new ReeveMachineEffects();
        var machine = await new MachineReferenceDriver(ReeveMachineWorlds.Build(
            probeOnly, started, new ReeveMachineWorldOptions { Mode = MachineLeafMode.Awaited, StartChain = [A, B], ExtraBlocks = [new ScriptTriggerProbeBlock(C)] }))
            .RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        machine.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        started.Starter.Starts.Should().ContainSingle().Which.Chain.Should().Equal(C, B, A);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_chain_of_ten_workflows_is_refused_by_depth_and_a_chain_that_holds_the_target_by_cycle()
    {
        var deep = Enumerable.Range(0, 10).Select(index => Guid.Parse($"dddddddd-dddd-dddd-dddd-{index:D12}")).ToList();

        var tooDeep = await new MachineReferenceDriver(World(new ReeveMachineEffects(), deep)).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        var cycle = await new MachineReferenceDriver(World(new ReeveMachineEffects(), [C, B])).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        tooDeep.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message.Should().Contain("maximum depth of 10");
        cycle.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message.Should().Contain("trigger cycle detected");
    }
}
