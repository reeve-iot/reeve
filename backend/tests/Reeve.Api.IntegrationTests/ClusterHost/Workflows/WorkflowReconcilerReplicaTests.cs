using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Api.IntegrationTests.ClusterHost.Workflows;

[Collection("IntegrationTests")]
public sealed class WorkflowReconcilerReplicaTests(ReeveApiFactory factory)
{
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_replica_that_forgets_a_deleted_workflow_ends_its_run_waiting_for_a_retry()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var host = factory.CreateClient();
        var block = new FailingBlockFactory($"replica.fails.{Guid.NewGuid():N}");
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput", configuration = new { } },
                new { id = "fail", blockTypeId = block.BlockTypeId, configuration = new { } }
            },
            edges = new[] { new { id = "only", sourceNodeId = "start", targetNodeId = "fail" } }
        });
        var retryAfterTenMinutes = """{"maxAttempts":2,"backoffStrategy":"fixed","initialDelayMs":600000}""";
        await using var peer = await StartReplicaAsync();
        var registries = new[] { factory.Services, peer.Services }
            .Select(services => services.GetRequiredService<WorkflowBlockRegistry>()).ToArray();
        foreach (var registry in registries)
            registry.ReplaceOwnedBlocks(block.BlockTypeId, [block]);
        try
        {
            var created = await host.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest(
                "Held deletion", null, SeededWorkflow.WellFormed(definition), null, null, RetryPolicyJson: retryAfterTenMinutes));
            created.EnsureSuccessStatusCode();
            var workflowId = (await created.Content.ReadCreatedWorkflowAsync()).Id;
            var engine = peer.Services.GetRequiredService<WorkflowEngine>();
            var run = engine.ExecuteAsync(workflowId, fire: null, inputParameters: null);

            await EventuallyAsync(async () =>
            {
                using var scope = peer.Services.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore()
                    .WorkflowExecutionStates.AsNoTracking().AnyAsync(row => row.WorkflowId == workflowId && row.Status == "Failed");
            }, "the first attempt failed and the run waits out its retry");

            (await host.DeleteAsync($"api/workflows/{workflowId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

            await EventuallyAsync(async () =>
            {
                using var scope = factory.Services.CreateScope();
                var entries = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().AuditEntries
                    .AsNoTracking().Where(entry => entry.EventType == "automation.run.cancelled_by_delete").ToListAsync();
                return entries.Any(entry => entry.UserId == TestAuthHandler.UserId &&
                    JsonElement.Parse(entry.MetadataJson!).GetProperty("workflowId").GetGuid() == workflowId);
            }, "the peer audits the run it held as cancelled by the delete, under the deleting user");

            await run.Awaiting(pending => pending.WaitAsync(Promptly)).Should().ThrowExactlyAsync<WorkflowRunCancelledException>(
                "the lease ends a run waiting for its retry as cancelled, which neither times out nor reaches the foreign key");

            block.Walks.Should().Be(1, "the run ended in its backoff without another attempt");
        }
        finally
        {
            foreach (var registry in registries)
                registry.RemoveOwnedBlocks(block.BlockTypeId, [block.BlockTypeId]);
        }
    }

    [Fact]
    public async Task A_deleted_workflows_coordinator_is_forgotten_on_every_replica_with_no_hint()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var host = factory.CreateClient();
        var created = await host.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest("Doomed", null, SeededWorkflow.StartOnly, null, null));
        var workflowId = (await created.Content.ReadCreatedWorkflowAsync()).Id;
        await using var first = await StartReplicaAsync();
        await using var second = await StartReplicaAsync();
        var engines = new[] { first, second }.Select(replica => replica.Services.GetRequiredService<WorkflowEngine>()).ToArray();
        foreach (var engine in engines)
            await engine.ExecuteAsync(workflowId, fire: null, inputParameters: null);
        engines.Select(engine => engine.CoordinatorCount).Should().NotBeEmpty().And.OnlyContain(
            count => count >= 1, "each replica ran the workflow, so each holds its coordinator");
        var before = engines.Select(engine => engine.CoordinatorCount).ToArray();

        (await host.DeleteAsync($"api/workflows/{workflowId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        for (var i = 0; i < engines.Length; i++)
        {
            var engine = engines[i];
            var expected = before[i] - 1;
            await EventuallyAsync(() => engine.CoordinatorCount == expected,
                $"replica {i} forgets the deleted workflow's coordinator");
        }
    }

    private Task<FencedReplica> StartReplicaAsync() => FencedReplica.StartServingAsync(factory);

    private static async Task EventuallyAsync(Func<bool> condition, string because) =>
        await EventuallyAsync(() => Task.FromResult(condition()), because);

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string because)
    {
        using var bound = new CancellationTokenSource(Promptly);
        while (!await condition())
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), bound.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Not within {Promptly.TotalSeconds:0} s: {because}.");
            }
        }
    }

    private sealed class FailingBlockFactory(string id) : IWorkflowBlockFactory
    {
        private int walks;

        public int Walks => Volatile.Read(ref walks);
        public string BlockTypeId { get; } = id;
        public string DisplayName => BlockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public bool IsIdempotent => true;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => new Failing(this);

        private sealed class Failing(FailingBlockFactory owner) : IWorkflowBlockPlugin
        {
            public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
                IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref owner.walks);
                throw new InvalidOperationException("The block fails by design.");
            }
        }
    }
}
