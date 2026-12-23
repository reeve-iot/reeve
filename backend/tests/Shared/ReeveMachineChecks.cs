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

    public static async Task<RecordedRun> RecordAsync(string name, Func<ReeveMachineEffects, MachineWorld> build)
    {
        var sides = new List<ReeveMachineEffects>();
        var record = await MachineHarness.RecordAsync(new MachineScenario(name, () =>
        {
            var effects = new ReeveMachineEffects();
            sides.Add(effects);
            return build(effects);
        }));
        return new RecordedRun(record, sides.Should().ContainSingle().Subject);
    }
}

internal sealed record RecordedRun(MachineRunRecord Record, ReeveMachineEffects Effects);
