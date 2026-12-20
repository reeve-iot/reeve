#pragma warning disable RWMACHINE001
using System.Text.Json;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

internal static class ReeveMachineChecks
{
    public static JsonElement OutputOf(MachineDriveResult run, string node, string output) =>
        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == node).Outputs![output];
}
