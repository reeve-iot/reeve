#pragma warning disable RWMACHINE001
using System.Text.Json;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;

namespace Reeve.Tests.Shared;

internal static class ReeveMachineChecks
{
    public static JsonElement OutputOf(MachineDriveResult run, string node, string output) =>
        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == node).Outputs![output];

    public static int WorldsWithoutEffect(MachineCutReport cut) => 2 * cut.CrashCuts - cut.SkippedLaterResumes;

    public static int ResumesInsideAWait(MachineCutReport cut) => cut.Resumes - cut.Cuts - (cut.CrashCuts - cut.SkippedLaterResumes);
}
