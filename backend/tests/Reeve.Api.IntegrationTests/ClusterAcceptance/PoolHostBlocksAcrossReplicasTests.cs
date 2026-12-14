using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.Automations;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Debug;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolHostBlocksAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string EchoedText = "echoed-by-the-pool-at-the-host";

    private const string RevealedValue = "plain-value-the-workflow-holds";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_workflow_debug_run_at_the_other_replica_with_a_block_of_the_type_in_the_pool_at_the_host_completes_and_its_output_is_read_there()
    {
        await RunAsync("pool-host-block-run", async rig =>
        {
            await ArrangeAsync(rig);
            var definition = Definition("pool-fixture.echo", new { Mode = "Plain" }, new { Text = new { type = "literal", literalValue = EchoedText } });

            var snapshot = await DebugRunAsync(rig, definition);

            snapshot.GetProperty("variablesJson").GetString().Should().Contain(EchoedText, "the block ran in the pool at the host and its output reached the run at the other replica");
        });
    }

    [Fact]
    public async Task A_block_at_the_other_replica_that_reveals_a_secret_input_gets_the_plaintext_the_workflow_holds()
    {
        await RunAsync("pool-host-block-reveal", async rig =>
        {
            await ArrangeAsync(rig);
            var definition = Definition(
                "pool-fixture.reveal", new { }, new { Headers = new { type = "literal", literalValue = new Dictionary<string, string> { ["Authorization"] = RevealedValue } } });

            var snapshot = await DebugRunAsync(rig, definition, workflow => ExpectStoredProtectedAsync(rig, workflow));

            var block = JsonDocument.Parse(snapshot.GetProperty("variablesJson").GetString()!).RootElement.GetProperty("block");
            var expectedDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"Authorization={RevealedValue}")));
            block.GetProperty("RevealedDigest").GetString().Should().Be(expectedDigest, "the pool at the host asked the replica that runs the workflow, which revealed the stored value");
            block.GetProperty("Revealed").GetProperty("Authorization").GetString().Should().Be("***", "the snapshot masks a value under a name the secret rule matches");
        });
    }

    [Fact]
    public async Task A_workflow_debug_run_at_the_other_replica_with_a_block_of_a_blocks_only_type_placed_in_the_pool_at_the_host_completes()
    {
        await RunAsync("pool-host-blocks-only-run", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            var process = rig.StartProcess(rig.BridgeB, pool);
            await Task.WhenAll(rig.InstallBlocksOnlyAsync(), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
            await rig.AssignAsync(rig.B, pool, PoolFixtureManifest.BlocksOnlyTypeId);
            await rig.WaitPlacedEverywhereAsync(pool, PoolFixtureManifest.BlocksOnlyTypeId);
            await Waits.UntilAsync(
                () => rig.C.Services.GetRequiredService<RemotePoolInstances>().HostOf(pool.Id) is not null,
                $"replica {rig.C.ReplicaId} reads the host of the pool {pool.Id} from the cluster roster",
                PoolHostBounds.StatusView(rig.C.Services));
            var definition = Definition("blocks-only.counting", new { }, new { Count = new { type = "literal", literalValue = 21 } });

            var snapshot = await DebugRunAsync(rig, definition);

            snapshot.GetProperty("nodeId").GetString().Should().Be("after", "the block ran in the pool at the host and the run at the other replica went on past it");
        });
    }

    private static async Task ExpectStoredProtectedAsync(PoolHostArrangement rig, WorkflowResponse workflow)
    {
        string stored;
        using (var scope = rig.C.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore();
            var version = await store.WorkflowVersions.AsNoTracking().Where(v => v.WorkflowId == workflow.Id)
                .OrderByDescending(v => v.VersionNumber).FirstAsync();
            stored = AuthorizationEntriesOf(JsonNode.Parse(version.DefinitionJson)!).Single();
        }

        stored.Should().StartWith("enc:", "a header whose name the secret rule matches is stored protected, not as the literal");
        stored.Should().NotContain(RevealedValue);
    }

    private static IEnumerable<string> AuthorizationEntriesOf(JsonNode node) => node switch
    {
        JsonObject obj => obj.SelectMany(property =>
            string.Equals(property.Key, "Authorization", StringComparison.OrdinalIgnoreCase) && property.Value is JsonValue value
                ? [(string)value!]
                : property.Value is null ? [] : AuthorizationEntriesOf(property.Value)),
        JsonArray array => array.Where(item => item is not null).SelectMany(item => AuthorizationEntriesOf(item!)),
        _ => [],
    };

    private static async Task ArrangeAsync(PoolHostArrangement rig)
    {
        var pool = await rig.CreatePoolAsync();
        var process = rig.StartProcess(rig.BridgeB, pool);
        await Task.WhenAll(rig.InstallAsync(), rig.WaitAdmittedAsync(rig.B, process, pool, PoolHostBounds.Admission));
        await rig.AssignAsync(rig.B, pool);
        await rig.WaitAssignedEverywhereAsync(pool);
        await Waits.UntilAsync(
            () => rig.C.Services.GetRequiredService<RemotePoolInstances>().HostOf(pool.Id) is not null,
            $"replica {rig.C.ReplicaId} reads the host of the pool {pool.Id} from the cluster roster",
            PoolHostBounds.StatusView(rig.C.Services));
    }

    private static string Definition(string blockTypeId, object configuration, object mappings) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
            new { id = "block", blockTypeId, configuration },
            new { id = "after", blockTypeId = "Math", configuration = new { A = 1, B = 1, Op = "Add" } },
            new { id = "out", blockTypeId = "WorkflowOutput", configuration = new { } },
        },
        edges = new object[]
        {
            new { id = "c1", sourceNodeId = "in1", targetNodeId = "block", mappings },
            new { id = "c2", sourceNodeId = "block", targetNodeId = "after", mappings = new { } },
            new { id = "c3", sourceNodeId = "after", targetNodeId = "out", mappings = new { } },
        },
    });

    private static async Task<JsonElement> DebugRunAsync(PoolHostArrangement rig, string definition, Func<WorkflowResponse, Task>? inspectStored = null)
    {
        var client = rig.C.Client;
        var created = await PoolHostArrangement.Within(
            client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest("Pool host block run", null, SeededWorkflow.WellFormed(definition), null, null)),
            PoolHostBounds.Rest,
            "the workflow is created");
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var workflow = await created.Content.ReadCreatedWorkflowAsync();
        workflow.CurrentVersionId.Should().NotBeNull("the block is registered at the replica that creates the workflow");
        try
        {
            if (inspectStored is not null)
            {
                await inspectStored(workflow);
            }

            var session = await PoolHostArrangement.Within(
                client.PostAsJsonAsync($"/api/workflows/{workflow.Id}/debug-sessions", new CreateDebugSessionRequest(BreakpointNodeIds: ["after"])),
                PoolHostBounds.Rest,
                "the debug session is created");
            session.StatusCode.Should().Be(HttpStatusCode.Created, await session.Content.ReadAsStringAsync());
            var sessionId = (await session.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>())!.Id;
            var execute = await PoolHostArrangement.Within(
                client.PostAsync($"/api/workflows/debug-sessions/{sessionId}/execute", null), PoolHostBounds.Rest, "the debug run starts");
            execute.StatusCode.Should().Be(HttpStatusCode.Accepted, await execute.Content.ReadAsStringAsync());
            JsonElement[] snapshots = [];
            await Waits.UntilAsync(
                async () =>
                {
                    snapshots = (await client.GetFromJsonAsync<JsonElement[]>($"/api/workflows/debug-sessions/{sessionId}/snapshots"))!;
                    if (snapshots.Length > 0)
                    {
                        return true;
                    }

                    var state = (await client.GetFromJsonAsync<WorkflowDebugSessionResponse>($"/api/workflows/debug-sessions/{sessionId}"))!;
                    if (state.Status is "Completed" or "Failed" or "Cancelled")
                    {
                        throw new InvalidOperationException(
                            $"The debug session ended as {state.Status} without a snapshot. {await RunErrorAsync(rig, state.WorkflowExecutionLogId)}");
                    }

                    return false;
                },
                "the run reaches the breakpoint after the block",
                PoolHostBounds.PoolStart);
            await client.DeleteAsync($"/api/workflows/debug-sessions/{sessionId}");
            return snapshots[0];
        }
        finally
        {
            await client.DeleteAsync($"/api/workflows/{workflow.Id}");
        }
    }

    private static async Task<string> RunErrorAsync(PoolHostArrangement rig, Guid? executionLogId)
    {
        if (executionLogId is null)
        {
            return "The session was never bound to an execution log.";
        }

        using var scope = rig.C.Services.CreateScope();
        return await WorkflowExecutionDiagnostics.DescribeAsync(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), executionLogId.Value);
    }

    private async Task RunAsync(string name, Func<PoolHostArrangement, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
        Exception? failure = null;
        try
        {
            await history(rig);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await rig.FinishAsync(failure);
        }
    }
}
