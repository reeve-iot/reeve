using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Automations;
using Reeve.Api.IntegrationTests.Automations;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Tests.Shared;
using ReeveWorkflow.Debug;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class RunStartAtPoolHostTests(ClusterAcceptanceFactory factory)
{
    private const string EchoedText = "echoed-in-the-run-at-the-pool-host";

    private readonly OwnerAskJournal atB = new();

    private readonly OwnerAskJournal atC = new();

    [Fact]
    public async Task A_debug_run_started_at_a_replica_without_the_pool_runs_at_the_pool_host_and_calls_its_block_there_without_a_forward()
    {
        await RunAsync("run-start-at-pool-host", async rig =>
        {
            var pool = await ArrangePoolAsync(rig, rig.B, rig.BridgeB);
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            await PoolHostArrangement.WaitHostKeyAsync(rig.C, rig.B, pool);
            var debug = await StartDebugRunAsync(rig, breakpoints: ["after"]);

            var snapshot = await debug.WaitPausedAtAsync("after");

            snapshot.GetProperty("variablesJson").GetString().Should().Contain(EchoedText, "the block ran in the pool and its output reached the run");
            atC.AskedOf(WorkflowDebugStartRouter.Kind).Should().Equal([PoolHostKey.Of(pool.Id)], "the replica the run was asked at sent the whole start to the pool host");
            atC.AskedOf(PoolTypeForwardWire.Kind).Should().BeEmpty("the run did not stay at the replica without the pool");
            atB.AskedOf(PoolTypeForwardWire.Kind).Should().BeEmpty("the run at the pool host calls its block in the local pool");
            await debug.DeleteAsync();
        });
    }

    [Fact]
    public async Task A_type_moved_to_a_pool_on_another_replica_while_the_run_is_paused_is_forwarded_there_by_the_run_at_the_old_host()
    {
        await RunAsync("run-start-moved-type", async rig =>
        {
            var first = await ArrangePoolAsync(rig, rig.B, rig.BridgeB);
            await rig.AssignAsync(rig.B, first);
            await rig.WaitAssignedEverywhereAsync(first);
            await PoolHostArrangement.WaitHostKeyAsync(rig.C, rig.B, first);
            var second = await ArrangePoolAsync(rig, rig.C, rig.BridgeC);
            var debug = await StartDebugRunAsync(rig, breakpoints: ["block", "after"]);
            await debug.WaitPausedAtAsync("block");
            atC.AskedOf(WorkflowDebugStartRouter.Kind).Should().Equal([PoolHostKey.Of(first.Id)], "the run started at the host of the pool its block was in");

            await rig.AssignAsync(rig.C, second);
            await rig.WaitAssignedEverywhereAsync(second);
            await PoolHostArrangement.WaitHostKeyAsync(rig.B, rig.C, second);
            await debug.ResumeAsync();
            var snapshot = await debug.WaitPausedAtAsync("after");

            snapshot.GetProperty("variablesJson").GetString().Should().Contain(EchoedText, "the block ran in the pool it was moved to");
            atB.AskedOf(PoolTypeForwardWire.Kind).Should().Contain(PoolHostKey.Of(second.Id),
                "each block call reads where its type is placed now, so the run at the old host forwards the call to the new one");
            await debug.DeleteAsync();
        });
    }

    private static async Task<PoolHostArrangement.HostedPool> ArrangePoolAsync(PoolHostArrangement rig, FencedReplica host, PoolReplicaBridge bridge)
    {
        var pool = await rig.CreatePoolAsync();
        var process = rig.StartProcess(bridge, pool);
        await Task.WhenAll(
            host == rig.B ? rig.InstallAsync() : Task.CompletedTask,
            rig.WaitAdmittedAsync(host, process, pool, PoolHostBounds.Admission));
        return pool;
    }

    private static string Definition() => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
            new { id = "block", blockTypeId = "pool-fixture.echo", configuration = new { Mode = "Plain" } },
            new { id = "after", blockTypeId = "Math", configuration = new { A = 1, B = 1, Op = "Add" } },
            new { id = "out", blockTypeId = "WorkflowOutput", configuration = new { } },
        },
        edges = new object[]
        {
            new { id = "c1", sourceNodeId = "in1", targetNodeId = "block", mappings = new { Text = new { type = "literal", literalValue = EchoedText } } },
            new { id = "c2", sourceNodeId = "block", targetNodeId = "after", mappings = new { } },
            new { id = "c3", sourceNodeId = "after", targetNodeId = "out", mappings = new { } },
        },
    });

    private static async Task<DebugRun> StartDebugRunAsync(PoolHostArrangement rig, string[] breakpoints)
    {
        var client = rig.C.Client;
        var created = await PoolHostArrangement.Within(
            client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest("Run start at the pool host", null, SeededWorkflow.WellFormed(Definition()), null, null)),
            PoolHostBounds.Rest,
            "the workflow is created");
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var workflow = await created.Content.ReadCreatedWorkflowAsync();
        var session = await PoolHostArrangement.Within(
            client.PostAsJsonAsync($"/api/workflows/{workflow.Id}/debug-sessions", new CreateDebugSessionRequest(BreakpointNodeIds: breakpoints)),
            PoolHostBounds.Rest,
            "the debug session is created");
        session.StatusCode.Should().Be(HttpStatusCode.Created, await session.Content.ReadAsStringAsync());
        var sessionId = (await session.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>())!.Id;
        var execute = await PoolHostArrangement.Within(
            client.PostAsync($"/api/workflows/debug-sessions/{sessionId}/execute", null), PoolHostBounds.Rest, "the debug run starts");
        execute.StatusCode.Should().Be(HttpStatusCode.Accepted, await execute.Content.ReadAsStringAsync());
        return new DebugRun(rig.C, workflow.Id, sessionId);
    }

    private async Task RunAsync(string name, Func<PoolHostArrangement, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name, atB.Record, atC.Record);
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

    private sealed class DebugRun(FencedReplica at, Guid workflowId, Guid sessionId)
    {
        public async Task<JsonElement> WaitPausedAtAsync(string nodeId)
        {
            JsonElement? paused = null;
            await Waits.UntilAsync(
                async () =>
                {
                    var snapshots = (await at.Client.GetFromJsonAsync<JsonElement[]>($"/api/workflows/debug-sessions/{sessionId}/snapshots"))!;
                    paused = snapshots.Cast<JsonElement?>().FirstOrDefault(snapshot => snapshot!.Value.GetProperty("nodeId").GetString() == nodeId);
                    if (paused is not null)
                    {
                        return true;
                    }

                    var state = (await at.Client.GetFromJsonAsync<WorkflowDebugSessionResponse>($"/api/workflows/debug-sessions/{sessionId}"))!;
                    if (state.Status is "Completed" or "Failed" or "Cancelled")
                    {
                        throw new InvalidOperationException($"The debug session ended as {state.Status} before it paused at {nodeId}.");
                    }

                    return false;
                },
                $"the run pauses at {nodeId}",
                PoolHostBounds.PoolStart);
            return paused!.Value;
        }

        public async Task ResumeAsync()
        {
            await Waits.UntilAsync(
                async () => (await at.Client.GetFromJsonAsync<WorkflowDebugSessionResponse>($"/api/workflows/debug-sessions/{sessionId}"))!.Status == "Paused",
                "the session reads as paused",
                PoolHostBounds.Rest);
            var resumed = await at.Services.GetRequiredService<IWorkflowDebugSessionService>().ResumeAsync(sessionId, null);
            resumed.Succeeded.Should().BeTrue($"the paused session takes the resume command, not {resumed.Outcome}");
        }

        public async Task DeleteAsync()
        {
            await at.Client.DeleteAsync($"/api/workflows/debug-sessions/{sessionId}");
            await at.Client.DeleteAsync($"/api/workflows/{workflowId}");
        }
    }
}
