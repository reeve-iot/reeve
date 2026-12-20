#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class PumpedBlockMachineTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static readonly Guid Scene = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private static readonly GraphStep Notify = new("n", "SendNotification")
    {
        Config = new Dictionary<string, object?> { ["Title"] = "Door", ["Message"] = "Open" },
    };

    private static readonly GraphStep Activate = new("s", "ActivateScene")
    {
        Literals = new Dictionary<string, object?> { ["Scene"] = Scene.ToString("D") },
    };

    private static async Task<(MachineCutReport Cut, IReadOnlyList<ReeveMachineEffects> Worlds, ReeveMachineEffects Reference, MachineDriveResult Run)> RunAsync(
        string name, GraphStep step)
    {
        var graph = MachineGraphs.Chain(step, new GraphStep("after", "recording"));
        var worlds = new List<ReeveMachineEffects>();
        var scenario = new MachineScenario(name, () =>
        {
            var effects = new ReeveMachineEffects();
            worlds.Add(effects);
            return ReeveMachineWorlds.Build(graph, effects);
        });
        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var reference = new ReeveMachineEffects();
        var run = await new MachineReferenceDriver(ReeveMachineWorlds.Build(graph, reference)).RunAsync();
        return (cut, worlds, reference, run);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_notification_is_sent_once_by_an_uninterrupted_run_and_never_twice_by_a_world_the_harness_cut()
    {
        var (cut, worlds, reference, run) = await RunAsync("send notification", Notify);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        reference.NotificationCount.Should().Be(1);
        cut.CrashCuts.Should().BeGreaterThan(0);
        worlds.Should().OnlyContain(effects => effects.NotificationCount <= 1);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_scene_is_activated_once_by_an_uninterrupted_run_and_by_every_world_that_finishes()
    {
        var (cut, worlds, reference, run) = await RunAsync("activate scene", Activate);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        reference.SceneCount.Should().Be(1);
        cut.Cuts.Should().BeGreaterThan(0);
        worlds.Should().OnlyContain(effects => effects.SceneCount >= 1);
    }
}
