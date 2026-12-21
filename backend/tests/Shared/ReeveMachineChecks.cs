#pragma warning disable RWMACHINE001
using System.Text.Json;
using AwesomeAssertions;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;

namespace Reeve.Tests.Shared;

internal static class ReeveMachineChecks
{
    public static JsonElement OutputOf(MachineDriveResult run, string node, string output) =>
        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == node).Outputs![output];

    public static int WorldsWithoutEffect(MachineCutReport cut) => 2 * cut.CrashCuts - cut.SkippedLaterResumes;

    public static int ResumesInsideAWait(MachineCutReport cut) => cut.Resumes - cut.Cuts - (cut.CrashCuts - cut.SkippedLaterResumes);

    public static async Task<DifferentialRun> DifferentialAsync(
        string name, Func<ReeveMachineEffects, MachineWorld> build, IReadOnlyList<MachineIntendedDifference>? intended = null)
    {
        var sides = new List<ReeveMachineEffects>();
        var scenario = new MachineScenario(name, () =>
        {
            var effects = new ReeveMachineEffects();
            sides.Add(effects);
            return build(effects);
        });
        var report = await MachineHarness.DifferentialAsync(scenario, intended ?? []);
        sides.Should().HaveCount(2);
        return new DifferentialRun(report, sides[0], sides[1]);
    }

    public static void AssertWalk(MachineDifferentialReport report)
    {
        report.OneXCalls.Should().Be(0);
        report.OneXParks.Should().Be(0);
        report.AppliedDifferences.Should().BeEmpty();
    }

    public static void AssertEngine(MachineDifferentialReport report, int calls, int parks)
    {
        report.OneXCalls.Should().Be(calls);
        report.OneXParks.Should().Be(parks);
        report.AppliedDifferences.Should().BeEmpty();
    }
}

internal sealed record DifferentialRun(MachineDifferentialReport Report, ReeveMachineEffects Machine, ReeveMachineEffects OneX);
