using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowRunRecordTests : IAsyncDisposable
{
    private const string Probe = ProbeLeafBlock.TypeId;

    private WorkflowRunWorld? world;

    public async ValueTask DisposeAsync()
    {
        if (world is not null)
        {
            await world.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_parked_run_finishes_on_the_versions_it_started_with_after_a_new_one_was_published(bool callee)
    {
        (string, string)[] aroundAWait = [("a", Probe), ("w", WaitBlock.DefaultTypeId), ("b", Probe)];
        world = await WorkflowRunWorld.StartAsync(
            1,
            callee ? [("s", "SubWorkflow")] : aroundAWait,
            new WorkflowRunWorldSettings { StoredPrograms = true, Callee = callee ? aroundAWait : null });
        world.Waits.Trigger("w", ["k"]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var parked = await world.ParkedAsync(id);
        await world.SupersedeAsync(callee ? world.CalleeId : world.WorkflowId);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        await world.Grain(world.Cluster.Silos[0], id).Deliver(new WorkflowRunDelivery("k", parked.WaitSequence, null, null));

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.CountOf("b").Should().Be(1);
    }

    [Fact]
    public async Task The_stored_outputs_of_a_run_mask_a_value_under_a_secret_name_and_keep_the_others()
    {
        world = await WorkflowRunWorld.StartAsync(1, [("a", Probe)], new WorkflowRunWorldSettings { StoredPrograms = true });
        var definition = JsonSerializer.Deserialize<WorkflowDefinition>(
            """
            {
              "nodes": [
                { "id": "start", "blockTypeId": "WorkflowInput" },
                { "id": "a", "blockTypeId": "probe" },
                { "id": "end", "blockTypeId": "WorkflowOutput" }
              ],
              "edges": [
                { "id": "c1", "sourceNodeId": "start", "targetNodeId": "a", "mappings": {} },
                { "id": "c2", "sourceNodeId": "a", "targetNodeId": "end", "mappings": {
                  "result": { "type": "literal", "literalValue": "open-value" },
                  "token": { "type": "literal", "literalValue": "super-secret-bearer" } } }
              ]
            }
            """, WorkflowGraphHelpers.JsonOptions)!;
        await world.RewriteDefinitionAsync(
            world.WorkflowId, definition, """[{"name":"result","type":"String"},{"name":"token","type":"String"}]""");
        var id = await world.AdmitAsync();

        await world.Grain(world.Cluster.Silos[0], id).Run();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.LogAsync(id)).OutputsJson.Should().Contain("open-value").And.Contain("***").And.NotContain("super-secret-bearer");
    }
}
