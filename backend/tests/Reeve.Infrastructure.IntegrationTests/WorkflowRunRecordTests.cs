using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Workflows.Starts;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Abstractions;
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

    [Fact]
    public async Task The_stored_step_of_a_block_masks_secrets_in_its_inputs_and_outputs_and_keeps_their_neighbours()
    {
        world = await WorkflowRunWorld.StartAsync(
            1, [("a", SecretBearingBlock.TypeId)],
            new WorkflowRunWorldSettings { StoredPrograms = true, RealWorkflowGrain = true, ExtraBlocks = [new SecretBearingBlock()] });
        var definition = JsonSerializer.Deserialize<WorkflowDefinition>(
            """
            {
              "nodes": [
                { "id": "start", "blockTypeId": "WorkflowInput" },
                { "id": "a", "blockTypeId": "secret-bearing", "configuration": {
                  "token": "expr:jsonPath(${trigger.token}, \"$\", \"String\")",
                  "room": "expr:jsonPath(${trigger.room}, \"$\", \"String\")",
                  "account": "expr:jsonPath(${trigger.auth}, \"$\", \"Map<String,String>\")" } }
              ],
              "edges": [ { "id": "c1", "sourceNodeId": "start", "targetNodeId": "a", "mappings": {} } ]
            }
            """, WorkflowGraphHelpers.JsonOptions)!;
        await world.RewriteDefinitionAsync(world.WorkflowId, definition);
        var command = new WorkflowStartCommand(world.WorkflowId)
        {
            Fire = new WorkflowFire
            {
                TriggerId = Guid.NewGuid(),
                FiredAtUtc = DateTimeOffset.UtcNow,
                Payload = new Dictionary<string, object?>
                {
                    ["token"] = "TRIGGER-SECRET",
                    ["room"] = "kitchen",
                    ["auth"] = new Dictionary<string, object?> { ["user"] = "bob", ["password"] = "NESTED-SECRET" },
                },
            },
        };

        var started = await world.FrontDoor(world.Cluster.Silos[0]).StartAsync(command, CancellationToken.None);
        var id = started.Should().BeOfType<WorkflowStartResult.Started>().Which.ExecutionId;

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepInputsAsync(id, "a")).Should().Contain("***").And.Contain("kitchen").And.Contain("bob")
            .And.NotContain("TRIGGER-SECRET").And.NotContain("NESTED-SECRET");
        (await world.StepOutputsAsync(id, "a")).Should().Contain("***").And.Contain("open-output")
            .And.NotContain("OUTPUT-SECRET");
    }

    private sealed class SecretBearingBlock : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public const string TypeId = "secret-bearing";

        public string BlockTypeId => TypeId;

        public string DisplayName => TypeId;

        public string Description => "";

        public string Category => "Actions";

        public bool IsIdempotent => true;

        public IReadOnlyCollection<BlockPortDefinition> Inputs =>
        [
            new("token", "Token", PortValueType.String, false),
            new("room", "Room", PortValueType.String, false),
            new("account", "Account", PortValueType.MapOf(PortValueType.String), false),
        ];

        public IReadOnlyCollection<BlockPortDefinition> Outputs =>
        [
            new("apiKey", "Api key", PortValueType.String, false),
            new("label", "Label", PortValueType.String, false),
        ];

        public IWorkflowBlockPlugin Create() => this;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["apiKey"] = "OUTPUT-SECRET", ["label"] = "open-output" });
    }
}
