using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Reeve.Api.IntegrationTests.Automations;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Debug;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolHostBlocksAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string EchoedText = "echoed-by-the-pool-at-the-host";

    private const string RevealedValue = "plain-value-the-workflow-holds";

    private static readonly TimeSpan DepartedHomeClosed = HostRegistryTimings.Expiry + HostRegistryTimings.RegisterInterval + PoolHostBounds.Settled;

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_workflow_debug_run_at_either_replica_executes_a_block_of_a_pooled_type_and_reads_its_output(bool atB)
    {
        await RunAsync($"pool-block-run-{(atB ? "b" : "c")}", async rig =>
        {
            await ArrangeAsync(rig);
            var definition = Definition("pool-fixture.echo", new { Mode = "Plain" }, new { Text = new { type = "literal", literalValue = EchoedText } });

            var snapshot = await DebugRunAsync(rig, atB ? rig.B : rig.C, definition);

            snapshot.GetProperty("variablesJson").GetString().Should().Contain(EchoedText, "the block ran in the pool and its output reached the run at the replica that runs it");
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_block_at_either_replica_that_reveals_a_secret_input_gets_the_plaintext_the_workflow_holds(bool atB)
    {
        await RunAsync($"pool-block-reveal-{(atB ? "b" : "c")}", async rig =>
        {
            await ArrangeAsync(rig);
            var definition = Definition(
                "pool-fixture.reveal", new { }, new { Headers = new { type = "literal", literalValue = new Dictionary<string, string> { ["Authorization"] = RevealedValue } } });

            var snapshot = await DebugRunAsync(rig, atB ? rig.B : rig.C, definition, workflow => ExpectStoredProtectedAsync(rig, workflow));

            var block = JsonDocument.Parse(snapshot.GetProperty("variablesJson").GetString()!).RootElement.GetProperty("block");
            var expectedDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"Authorization={RevealedValue}")));
            block.GetProperty("RevealedDigest").GetString().Should().Be(expectedDigest, "the pool asked the replica that runs the workflow, which revealed the stored value");
            block.GetProperty("Revealed").GetProperty("Authorization").GetString().Should().Be("***", "the snapshot masks a value under a name the secret rule matches");
        });
    }

    [Fact]
    public async Task A_workflow_debug_run_at_the_other_replica_with_a_block_of_a_blocks_only_type_placed_in_a_pool_completes()
    {
        await RunAsync("pool-blocks-only-run", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallBlocksOnlyAsync();
            await rig.AssignAsync(rig.B, pool, PoolFixtureManifest.BlocksOnlyTypeId);
            await rig.WaitPlacedEverywhereAsync(pool, PoolFixtureManifest.BlocksOnlyTypeId);
            var definition = Definition("blocks-only.counting", new { }, new { Count = new { type = "literal", literalValue = 21 } });

            var snapshot = await DebugRunAsync(rig, rig.C, definition);

            snapshot.GetProperty("nodeId").GetString().Should().Be("after", "the block ran in the pool and the run went on past it");
        });
    }

    [Fact]
    public async Task A_run_scope_whose_home_replica_stops_is_closed_and_later_calls_answer_not_running()
    {
        await RunAsync("pool-block-home-departed", async rig =>
        {
            await ArrangeAsync(rig);
            var scope = await OpenRunScopeAsync(rig.C);
            var pool = rig.B.Services.GetRequiredService<IPoolClientRoster>().Connected().Single();
            var grain = pool.Client.GetGrain<ITypeScopeGrain>(ScopeKeys.Of(scope.PluginTypeId, scope.BindingId));
            var probe = new PoolCall(BlockTargets.Execute, ReadOnlyMemory<byte>.Empty, scope.BindingId, null);
            (await grain.Call(probe)).Should().NotBeOfType<CallResult.NotRunning>("the scope is open while the run that opened it lives");

            await PoolHostArrangement.WaitRegistryKnowsLiveReplicasAsync(rig.B);
            await rig.StopAsync(rig.C);

            await Waits.UntilAsync(
                async () => await grain.Call(probe) is CallResult.NotRunning,
                "the pool closed the scope that the stopped replica opened",
                DepartedHomeClosed);
        });
    }

    [Fact]
    public async Task A_pooled_block_in_flight_when_its_replica_stops_finishes_and_the_run_completes_on_another_once()
    {
        await RunAsync("pool-block-stop", async rig =>
        {
            await ArrangeAsync(rig);
            var gate = rig.Probe.Path + ".go";
            var definition = Definition(
                "pool-fixture.parking",
                new { },
                new { Probe = new { type = "literal", literalValue = rig.Probe.Path }, Gate = new { type = "literal", literalValue = gate } });
            var workflowId = await CreateWorkflowAsync(rig, rig.C, definition);
            var fleet = factory.Services.GetRequiredService<ReplicaEligibility>();
            fleet.Fence();
            try
            {
                var run = factory.Services.GetRequiredService<IManualWorkflowRuns>()
                    .RunAsync(new ManualWorkflowRun(workflowId, new Dictionary<string, object?>(), RecordLogEntries: true), CancellationToken.None);
                await rig.Probe.WaitForLineAsync("entered");
                var executionId = await ExecutionOfAsync(workflowId);
                var hosting = await HostOfAsync(rig, executionId);
                var stoppingBegan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using var registration = hosting.Services.GetRequiredService<IHostApplicationLifetime>()
                    .ApplicationStopping.Register(() => stoppingBegan.TrySetResult());

                var stop = rig.StopAsync(hosting);
                await PoolHostArrangement.Within(stoppingBegan.Task, PoolHostBounds.Rest, "the hosting replica begins to stop");
                await File.WriteAllTextAsync(gate, string.Empty);
                await PoolHostArrangement.Within(stop, PoolHostBounds.Rest, "the replica stops");
                await PoolHostArrangement.Within(run, PoolHostBounds.PoolStart, "the run ends");

                await using var scope = factory.Services.CreateAsyncScope();
                var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                var log = await database.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().SingleAsync(item => item.Id == executionId);
                log.Status.Should().Be(
                    WorkflowExecutionStatus.Succeeded, await WorkflowExecutionDiagnostics.DescribeAsync(database, executionId));
                rig.Probe.Lines().Should().Equal("entered");
            }
            finally
            {
                fleet.TryReadmit(fleet.Fences);
            }
        });
    }

    private static async Task<Guid> CreateWorkflowAsync(PoolHostArrangement rig, FencedReplica at, string definition)
    {
        await rig.WaitConnectedAtFactoryHostAsync();
        var created = await PoolHostArrangement.Within(
            at.Client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest("Pool block stop", null, SeededWorkflow.WellFormed(definition), null, null)),
            PoolHostBounds.Rest,
            "the workflow is created");
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadCreatedWorkflowAsync()).Id;
    }

    private async Task<Guid> ExecutionOfAsync(Guid workflowId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .Where(log => log.WorkflowId == workflowId).Select(log => log.Id).SingleAsync();
    }

    private async Task<FencedReplica> HostOfAsync(PoolHostArrangement rig, Guid executionId)
    {
        var grains = factory.Services.GetRequiredService<IBackendCluster>().Grains;
        var grain = grains.GetGrain<IWorkflowRunGrain>(executionId).GetGrainId();
        var statistics = await grains.GetGrain<IManagementGrain>(0).GetDetailedGrainStatistics();
        var address = statistics.Single(active => active.GrainId == grain).SiloAddress;
        var replicas = factory.Services.GetRequiredService<BackendReplicas>();
        return new[] { rig.B, rig.C }.Single(replica => address.Equals(replicas.AddressOf(replica.ReplicaId)));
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
        await rig.InstallAsync();
        await rig.AssignAsync(rig.B, pool);
        await rig.WaitAssignedEverywhereAsync(pool);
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

    private static async Task<JsonElement> DebugRunAsync(
        PoolHostArrangement rig, FencedReplica at, string definition, Func<WorkflowResponse, Task>? inspectStored = null)
    {
        var run = await StartDebugRunAsync(rig, at, definition, breakpoint: "after", inspectStored);
        try
        {
            return await run.WaitPausedAsync();
        }
        finally
        {
            await run.DeleteAsync();
        }
    }

    private static async Task<DebugRun> StartDebugRunAsync(
        PoolHostArrangement rig, FencedReplica at, string definition, string breakpoint, Func<WorkflowResponse, Task>? inspectStored = null)
    {
        await rig.WaitConnectedAtFactoryHostAsync();
        var client = at.Client;
        var created = await PoolHostArrangement.Within(
            client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest("Pool block run", null, SeededWorkflow.WellFormed(definition), null, null)),
            PoolHostBounds.Rest,
            "the workflow is created");
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var workflow = await created.Content.ReadCreatedWorkflowAsync();
        workflow.CurrentVersionId.Should().NotBeNull("the block is registered at the replica that creates the workflow");
        if (inspectStored is not null)
        {
            await inspectStored(workflow);
        }

        var session = await PoolHostArrangement.Within(
            client.PostAsJsonAsync($"/api/workflows/{workflow.Id}/debug-sessions", new CreateDebugSessionRequest(BreakpointNodeIds: [breakpoint])),
            PoolHostBounds.Rest,
            "the debug session is created");
        session.StatusCode.Should().Be(HttpStatusCode.Created, await session.Content.ReadAsStringAsync());
        var sessionId = (await session.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>())!.Id;
        var execute = await PoolHostArrangement.Within(
            client.PostAsync($"/api/workflows/debug-sessions/{sessionId}/execute", null), PoolHostBounds.Rest, "the debug run starts");
        execute.StatusCode.Should().Be(HttpStatusCode.Accepted, await execute.Content.ReadAsStringAsync());
        return new DebugRun(rig, at, workflow.Id, sessionId);
    }

    private sealed class DebugRun(PoolHostArrangement rig, FencedReplica at, Guid workflowId, Guid sessionId)
    {
        public async Task<JsonElement> WaitPausedAsync()
        {
            await Waits.UntilAsync(
                async () =>
                {
                    var state = (await at.Client.GetFromJsonAsync<WorkflowDebugSessionResponse>($"/api/workflows/debug-sessions/{sessionId}"))!;
                    if (state.Status == "Paused")
                    {
                        return true;
                    }

                    if (state.Status is "Completed" or "Failed" or "Cancelled")
                    {
                        throw new InvalidOperationException(
                            $"The debug session ended as {state.Status} without a snapshot. {await RunErrorAsync(rig, at, state.WorkflowExecutionLogId)}");
                    }

                    return false;
                },
                "the run pauses at the breakpoint after the block",
                PoolHostBounds.PoolStart);
            var snapshots = (await at.Client.GetFromJsonAsync<JsonElement[]>($"/api/workflows/debug-sessions/{sessionId}/snapshots"))!;
            return snapshots[0];
        }

        public async Task DeleteAsync()
        {
            await at.Client.DeleteAsync($"/api/workflows/debug-sessions/{sessionId}");
            await at.Client.DeleteAsync($"/api/workflows/{workflowId}");
        }
    }

    private static async Task<string> RunErrorAsync(PoolHostArrangement rig, FencedReplica at, Guid? executionLogId)
    {
        if (executionLogId is null)
        {
            return "The session was never bound to an execution log.";
        }

        using var scope = at.Services.CreateScope();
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

    private static async Task<PooledScope> OpenRunScopeAsync(FencedReplica at)
    {
        await using var services = at.Services.CreateAsyncScope();
        var owner = at.Services.GetRequiredService<PooledPartsRegistrar>().CurrentOf(PoolHostArrangement.PluginTypeId)
            ?? throw new InvalidOperationException("The replica holds no parts of the fixture type.");
        var facade = await PluginExtensionGrantScope.BuildAsync(
            services.ServiceProvider, owner.PluginTypeId, owner.RequestedFallback, NullLogger.Instance, builtOn: null, CancellationToken.None);
        var request = owner.ScopeRequest(PluginExtensionGrantScope.DeriveInstanceId(owner.PluginTypeId), facade)
            with { Run = new PooledRunContext(TestAuthHandler.UserId, Guid.NewGuid(), ImmutableStack<Guid>.Empty) };
        return await at.Services.GetRequiredService<ITypeScopes>().OpenAsync(request, CancellationToken.None);
    }
}
